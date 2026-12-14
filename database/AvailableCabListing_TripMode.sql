/*
  USP_GetAvailableCabListing  (Oneway / RoundTrip / Airport / Local trip modes + automatic local package selection)

  AUTOMATIC PACKAGE SELECTION (Oneway and RoundTrip only)
  --------------------------------------------------------
  For every vehicle the normal trip fare (NormalFare.NormalTripRate, excluding GST / platform / airport charges) is
  calculated first. Then, among the ACTIVE local packages the vendor has an ACTIVE rate for (for the vehicle's
  category), the eligible ones are those where
        package.Kms  >= TotalCalculatedKm      (the package km limit covers the whole calculated trip)
    AND package.Rate <  normal trip fare       (the package is strictly cheaper than the normal fare)
    AND package.Rate > 0 AND package.Kms > 0   (an incorrectly configured package is never selected)
  The eligible package with the LOWEST rate wins (ties: smaller km limit, then lower LocalPackageId).
  - A package wins  : OriginalAmount = package rate, GST = the package rate's GST, ExtraKm / ExtraKmAmount = 0,
                      PackageStatus = 'Applied' and the package columns are filled.
  - No package wins : the normal trip fare is used unchanged, the package columns are NULL (the UI hides them) and
                      PackageStatus says why: NotConfigured | KmsExceeded | RateExceeded | Unavailable.
  The package rate is applied once; the platform fee and GST are calculated on whichever base fare is used.
  A @LocalPackageId sent for Oneway / RoundTrip is ignored (the selection is automatic), so a stale id can never
  produce a different fare than the booking is validated against. Local mode still prices the package it is given.

  The booking side re-validates the package through dbo.USP_GetLocalPackageRate (LocalPackageBooking.sql).
*/
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

ALTER PROCEDURE [dbo].[USP_GetAvailableCabListing]
(
    @VendorId INT = NULL,
    @FromDate DATE = NULL,
    @ToDate DATE = NULL,

    -- Pagination
    @CurrentPage INT = 1,
    @PageSize INT = 10,
    @Keyword NVARCHAR(100) = NULL,

    -- Vehicle filters
    @VehicleType VARCHAR(200) = NULL,
    @Seats INT = -1,
    @Recommended INT = NULL,

    -- Pickup / Drop place details
    @PickupPlaceId NVARCHAR(300) = NULL,
    @PickupLatitude DECIMAL(9,6) = NULL,
    @PickupLongitude DECIMAL(9,6) = NULL,
    @DropPlaceId NVARCHAR(300) = NULL,
    @DropLatitude DECIMAL(9,6) = NULL,
    @DropLongitude DECIMAL(9,6) = NULL,

    -- API calculated distance
    @Km DECIMAL(10,2) = 0,

    -- Trip mode
    @Mode VARCHAR(20) = NULL,
    @RateAlgorithm INT = 100,
    @AirportTerminalId INT = NULL,
    @AirportDirection VARCHAR(10) = NULL,
    @YardDistances XML = NULL,

    -- Optional single vehicle filter
    @VehicleDetailsId INT = NULL,

    -- Razorpay platform fee percentage
    @RazorpayPlatformPercentage DECIMAL(9,4) = 0,

    -- LOCAL mode: the selected local package. Ignored for Oneway / RoundTrip (automatic selection).
    @LocalPackageId INT = NULL,

    -- Fuel type (FuelTypeMaster.FuelTypeId) and AC configuration filters. NULL = no filter.
    @FuelTypeId INT = NULL,
    @IsAC BIT = NULL
)
AS
BEGIN
    SET NOCOUNT ON;

    ------------------------------------------------
    -- 1. Validate Input Parameters
    ------------------------------------------------

    SET @CurrentPage =
        CASE
            WHEN ISNULL(@CurrentPage, 0) < 1 THEN 1
            ELSE @CurrentPage
        END;

    SET @PageSize =
        CASE
            WHEN ISNULL(@PageSize, 0) < 1 THEN 10
            ELSE @PageSize
        END;

    SET @Keyword = NULLIF(LTRIM(RTRIM(@Keyword)), '');
    SET @VehicleType = NULLIF(LTRIM(RTRIM(@VehicleType)), '');
    SET @PickupPlaceId = NULLIF(LTRIM(RTRIM(@PickupPlaceId)), '');
    SET @DropPlaceId = NULLIF(LTRIM(RTRIM(@DropPlaceId)), '');

    SET @Km =
        CASE
            WHEN ISNULL(@Km, 0) > 0 THEN @Km
            ELSE 0
        END;

    SET @RazorpayPlatformPercentage =
        ISNULL(@RazorpayPlatformPercentage, 0);

    IF @VehicleType = '0'
        SET @VehicleType = NULL;

    IF @Recommended NOT IN (0, 1)
        SET @Recommended = NULL;

    IF @VehicleDetailsId <= 0
        SET @VehicleDetailsId = NULL;

    -- 0 / negative fuel type = no fuel filter
    IF @FuelTypeId <= 0
        SET @FuelTypeId = NULL;

    ------------------------------------------------
    -- 1a. Trip Mode
    ------------------------------------------------

    SET @Mode =
        CASE UPPER(NULLIF(LTRIM(RTRIM(@Mode)), ''))
            WHEN 'ONEWAY' THEN 'Oneway'
            WHEN 'ROUNDTRIP' THEN 'RoundTrip'
            WHEN 'AIRPORT' THEN 'Airport'
            WHEN 'LOCAL' THEN 'Local'
            ELSE NULLIF(LTRIM(RTRIM(@Mode)), '')
        END;

    IF @Mode IS NOT NULL
       AND @Mode NOT IN ('Oneway', 'RoundTrip', 'Airport', 'Local')
    BEGIN
        RAISERROR
        (
            'Mode must be Oneway, RoundTrip, Airport or Local.',
            16,
            1
        );
        RETURN;
    END;

    DECLARE @UseTripMode BIT =
        CASE
            WHEN @Mode IN ('Oneway', 'RoundTrip', 'Airport') THEN 1
            ELSE 0
        END;

    DECLARE @UseLocal BIT =
        CASE
            WHEN @Mode = 'Local' AND @LocalPackageId IS NOT NULL THEN 1
            ELSE 0
        END;

    -- Automatic package selection: every Oneway / RoundTrip listing, whether or not the client sent a package id.
    DECLARE @UsePackage BIT =
        CASE
            WHEN @Mode IN ('Oneway', 'RoundTrip') THEN 1
            ELSE 0
        END;

    SET @RateAlgorithm = ISNULL(@RateAlgorithm, 100);

    SET @AirportDirection =
        CASE UPPER(NULLIF(LTRIM(RTRIM(@AirportDirection)), ''))
            WHEN 'PICKUP' THEN 'Pickup'
            WHEN 'DROP' THEN 'Drop'
            ELSE NULLIF(LTRIM(RTRIM(@AirportDirection)), '')
        END;

    -- 100% = Yard -> Pickup -> Drop
    -- 150% = Yard -> Pickup -> Drop + 50% of Drop -> Yard distance
    -- 200% = Yard -> Pickup -> Drop + 100% of Drop -> Yard distance
    --
    -- MinimumKMRate is applied only ONCE to the effective distance.

    DECLARE @ReturnFactor DECIMAL(5,2) = 0.00;

    IF @Mode IN ('Oneway', 'Airport')
    BEGIN
        SET @ReturnFactor =
            CASE @RateAlgorithm
                WHEN 100 THEN 0.00
                WHEN 150 THEN 0.50
                WHEN 200 THEN 1.00
                ELSE NULL
            END;

        IF @ReturnFactor IS NULL
        BEGIN
            RAISERROR
            (
                'RateAlgorithm must be 100, 150 or 200 for Oneway and Airport modes.',
                16,
                1
            );
            RETURN;
        END;
    END;

    IF @UseTripMode = 1
    BEGIN
        IF @Km <= 0
        BEGIN
            RAISERROR
            (
                'The customer journey distance is required for the selected mode.',
                16,
                1
            );
            RETURN;
        END;

        IF @Mode = 'Airport'
           AND
           (
               @AirportTerminalId IS NULL
               OR @AirportDirection NOT IN ('Pickup', 'Drop')
               OR @AirportDirection IS NULL
           )
        BEGIN
            RAISERROR
            (
                'Airport mode requires AirportTerminalId and AirportDirection (Pickup or Drop).',
                16,
                1
            );
            RETURN;
        END;
    END;

    ------------------------------------------------
    -- 1b. Yard Distances
    ------------------------------------------------

    DECLARE @YardDist TABLE
    (
        YardId INT PRIMARY KEY,
        ToPickupKm DECIMAL(10,2) NULL,
        ToDropKm DECIMAL(10,2) NULL
    );

    IF @UseTripMode = 1
       AND @YardDistances IS NOT NULL
    BEGIN
        INSERT INTO @YardDist
        (
            YardId,
            ToPickupKm,
            ToDropKm
        )
        SELECT
            X.YardId,
            MAX(X.ToPickupKm),
            MAX(X.ToDropKm)
        FROM
        (
            SELECT
                Y.value('@Id', 'INT') AS YardId,
                Y.value('@ToPickupKm', 'DECIMAL(10,2)') AS ToPickupKm,
                Y.value('(@ToDropKm)[1]', 'DECIMAL(10,2)') AS ToDropKm
            FROM @YardDistances.nodes('/Yards/Yard') AS T(Y)
        ) X
        WHERE X.YardId IS NOT NULL
        GROUP BY X.YardId;
    END;

    ------------------------------------------------
    -- 1c. Vehicle Type List
    ------------------------------------------------

    DECLARE @VehicleTypeList TABLE
    (
        VehicleCategoryId INT PRIMARY KEY
    );

    IF @VehicleType IS NOT NULL
    BEGIN
        DECLARE @VehicleTypeXml XML =
            CAST
            (
                '<x>'
                + REPLACE(@VehicleType, ',', '</x><x>')
                + '</x>' AS XML
            );

        INSERT INTO @VehicleTypeList
        (
            VehicleCategoryId
        )
        SELECT DISTINCT
            CAST(V.VehicleTypeValue AS INT)
        FROM @VehicleTypeXml.nodes('/x') AS T(N)
        CROSS APPLY
        (
            SELECT
                LTRIM(RTRIM(N.value('.', 'VARCHAR(20)')))
                    AS VehicleTypeValue
        ) V
        WHERE
            V.VehicleTypeValue <> ''
            AND V.VehicleTypeValue NOT LIKE '%[^0-9]%'
            AND LEN(V.VehicleTypeValue) <= 10
            AND
            (
                LEN(V.VehicleTypeValue) < 10
                OR V.VehicleTypeValue <= '2147483647'
            )
            AND CAST(V.VehicleTypeValue AS BIGINT) > 0;
    END;

    ------------------------------------------------
    -- 1d. General Variables
    ------------------------------------------------

    DECLARE @SearchKeyword NVARCHAR(202);
    DECLARE @AvailabilityFromDate DATE;
    DECLARE @AvailabilityToDate DATE;
    DECLARE @Days INT;
    DECLARE @Now DATETIME2(3) = SYSDATETIME();

    DECLARE @StartRow BIGINT;
    DECLARE @TotalRecords BIGINT;
    DECLARE @TotalPages BIGINT;

    SET @SearchKeyword =
        CASE
            WHEN @Keyword IS NOT NULL
            THEN '%' + @Keyword + '%'
            ELSE NULL
        END;

    ------------------------------------------------
    -- 2. Set Availability Dates
    ------------------------------------------------

    SET @AvailabilityFromDate =
        ISNULL
        (
            @FromDate,
            ISNULL(@ToDate, CAST(GETDATE() AS DATE))
        );

    SET @AvailabilityToDate =
        ISNULL
        (
            @ToDate,
            ISNULL(@FromDate, CAST(GETDATE() AS DATE))
        );

    IF @AvailabilityFromDate > @AvailabilityToDate
    BEGIN
        RAISERROR('FromDate cannot be greater than ToDate.', 16, 1);
        RETURN;
    END;

    SET @Days =
        DATEDIFF
        (
            DAY,
            @AvailabilityFromDate,
            @AvailabilityToDate
        ) + 1;

    IF NOT
    (
        (
            @PickupPlaceId IS NOT NULL
            OR
            (
                @PickupLatitude IS NOT NULL
                AND @PickupLongitude IS NOT NULL
            )
        )
        AND
        (
            @UseLocal = 1
            OR @DropPlaceId IS NOT NULL
            OR
            (
                @DropLatitude IS NOT NULL
                AND @DropLongitude IS NOT NULL
            )
        )
    )
    BEGIN
        RAISERROR
        (
            'Pickup and drop locations are required.',
            16,
            1
        );
        RETURN;
    END;

    SET @StartRow =
        (CAST(@CurrentPage AS BIGINT) - 1) * @PageSize;

    ------------------------------------------------
    -- 3. Sector-to-City Mapping
    ------------------------------------------------

    ;WITH SectorCity AS
    (
        SELECT
            SM.SectorId,
            SM.CityId
        FROM TransportSectorMaster SM
        WHERE SM.IsActive = 1
          AND SM.CityId IS NOT NULL

        UNION

        SELECT
            SL.SectorId,
            SL.CityId
        FROM TransportSectorLocation SL
        INNER JOIN TransportSectorMaster SM
            ON SM.SectorId = SL.SectorId
        WHERE SM.IsActive = 1
          AND SL.CityId IS NOT NULL
    ),

    ------------------------------------------------
    -- 4. Eligible Physical Vehicles
    --    (every listing filter EXCEPT fuel type / AC; used for the
    --     per-card fuel type and AC option lists)
    ------------------------------------------------

    EligibleVehicles AS
    (
        SELECT
            VD.VehicleDetailsId,
            VVM.VehicleId,
            VVM.VendorId,
            VVM.VehicleCategoryId,
            VD.VehicleBrandId,
            VD.AreaOfOperation,
            VD.IsAC,

            -- Fuel type from FuelTypeMaster
            VD.FuelTypeId,
            FTM.FuelTypeName,

            VB.VehicleName,
            VC.SeatingCapacity,

            BookingConflict.IsBooked,
            BookingConflict.NextAvailableDate,

            CASE
                WHEN
                    NOT EXISTS
                    (
                        SELECT 1
                        FROM TransportVendorSectorDetails TVSD
                        WHERE TVSD.VendorId = VVM.VendorId
                    )
                    OR VD.AreaOfOperation IS NULL
                    OR NOT EXISTS
                    (
                        SELECT 1
                        FROM SectorCity VehicleSC
                        WHERE VehicleSC.SectorId = VD.AreaOfOperation
                          AND NOT EXISTS
                          (
                              SELECT 1
                              FROM TransportVendorSectorDetails TVSD
                              INNER JOIN SectorCity VendorSC
                                  ON VendorSC.SectorId =
                                     TVSD.TransportVendorSectorId
                              WHERE TVSD.VendorId = VVM.VendorId
                                AND VendorSC.CityId = VehicleSC.CityId
                          )
                    )
                THEN 1
                ELSE 0
            END AS IsSectorValid

        FROM TransportVendorVehilceDetails VD

        INNER JOIN TransportVendorVehicleMaster VVM
            ON VVM.VehicleId = VD.VehicleId

        INNER JOIN TransportVendorMaster VM
            ON VM.VendorId = VVM.VendorId

        INNER JOIN TransportVehicleCategory VC
            ON VC.VehicleCategoryId = VVM.VehicleCategoryId

        INNER JOIN TransportVehicleBrand VB
            ON VB.VehicleBrandId = VD.VehicleBrandId

        -- Fuel type lookup
        LEFT JOIN FuelTypeMaster FTM
            ON FTM.FuelTypeId = VD.FuelTypeId
           AND FTM.IsActive = 1

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN COUNT(*) > 0 THEN 1
                    ELSE 0
                END AS IsBooked,

                CASE
                    WHEN COUNT(*) > 0
                    THEN DATEADD
                    (
                        DAY,
                        1,
                        MAX
                        (
                            COALESCE
                            (
                                CAST(T.ToDate AS DATE),
                                CAST(T.FromDate AS DATE)
                            )
                        )
                    )
                    ELSE NULL
                END AS NextAvailableDate

            FROM VehicleTripMaster T

            LEFT JOIN VehicleBookingMaster HVBM
                ON HVBM.VehicleTripMasterId = T.VehicleTripMasterId

            LEFT JOIN TaxHiBEBookings HB
                ON HB.VehicleBookingMasterId =
                   HVBM.VehicleBookingMasterId

            WHERE
                T.VehicleDetailsId = VD.VehicleDetailsId
                AND T.VendorId = VVM.VendorId
                AND T.FromDate IS NOT NULL
                AND
                (
                    HB.BookingId IS NULL
                    OR HB.BookingStatus = 'Confirmed'
                    OR
                    (
                        HB.BookingStatus = 'Pending'
                        AND HB.HoldExpiresAt > @Now
                    )
                )
                AND
                (
                    (
                        T.ToDate IS NOT NULL
                        AND CAST(T.FromDate AS DATE)
                            <= @AvailabilityToDate
                        AND CAST(T.ToDate AS DATE)
                            >= @AvailabilityFromDate
                    )
                    OR
                    (
                        T.ToDate IS NULL
                        AND CAST(T.FromDate AS DATE)
                            BETWEEN @AvailabilityFromDate
                            AND @AvailabilityToDate
                    )
                )
        ) BookingConflict

        WHERE
            VD.IsActive = 1
            AND ISNULL(VD.IsDeActivate, 0) = 0
            AND VVM.IsActive = 1
            AND VM.IsActive = 1
            AND VC.IsActive = 1
            AND VB.IsActive = 1

            AND
            (
                @VendorId IS NULL
                OR VVM.VendorId = @VendorId
            )

            AND
            (
                @VehicleType IS NULL
                OR EXISTS
                (
                    SELECT 1
                    FROM @VehicleTypeList VTL
                    WHERE VTL.VehicleCategoryId =
                          VVM.VehicleCategoryId
                )
            )

            AND
            (
                @Seats = -1
                OR @Seats IS NULL
                OR VC.SeatingCapacity = @Seats
            )

            AND
            (
                @VehicleDetailsId IS NULL
                OR VD.VehicleDetailsId = @VehicleDetailsId
            )

            AND
            (
                @UseLocal = 1
                OR EXISTS
                (
                    SELECT 1
                    FROM TransportVendorRateDetails RD
                    WHERE RD.VendorId = VVM.VendorId
                      AND RD.VehicleCategoryId = VVM.VehicleCategoryId
                      AND RD.SectorId = VD.AreaOfOperation
                      AND RD.IsActive = 1
                      AND
                      (
                          (
                              RD.ContractFromDate
                                  <= @AvailabilityToDate
                              AND RD.ContractToDate
                                  >= @AvailabilityFromDate
                          )
                          OR RD.ContractFromDate IS NULL
                      )
                )
            )

            AND
            (
                @UseLocal = 0
                OR EXISTS
                (
                    SELECT 1
                    FROM TransportVendorLocalPackageRate LR
                    INNER JOIN LocalPackageMaster LP
                        ON LP.LocalPackageId = LR.LocalPackageId
                    WHERE LR.VendorId = VVM.VendorId
                      AND LR.VehicleCategoryId = VVM.VehicleCategoryId
                      AND LR.LocalPackageId = @LocalPackageId
                      AND LR.IsActive = 1
                      AND LP.IsActive = 1
                )
            )
    ),

    ------------------------------------------------
    -- 4a. Base Physical Vehicles
    --     eligible vehicles narrowed by the selected
    --     fuel type and AC configuration (NULL = no filter)
    ------------------------------------------------

    BaseVehicles AS
    (
        SELECT EV.*
        FROM EligibleVehicles EV
        WHERE
            (
                @FuelTypeId IS NULL
                OR EV.FuelTypeId = @FuelTypeId
            )
            AND
            (
                @IsAC IS NULL
                OR EV.IsAC = @IsAC
            )
    ),

    ------------------------------------------------
    -- 5. Vehicle Listing, Pricing and Fare Calculation
    ------------------------------------------------

    VehicleListing AS
    (
        SELECT
            BV.VendorId,
            BV.VehicleId,
            BV.VehicleDetailsId,
            BV.VehicleCategoryId,
            BV.VehicleBrandId,
            BV.VehicleName,

            ImageInfo.VehicleImageURL,
            DistanceInfo.DistanceInKm,

            -- Individual vehicle AC configuration
            CASE
                WHEN BV.SeatingCapacity IS NULL
                THEN
                    CASE
                        WHEN BV.IsAC = 1 THEN 'AC Cab'
                        WHEN BV.IsAC = 0 THEN 'Non-AC Cab'
                        ELSE 'Cab'
                    END
                ELSE
                    CAST(BV.SeatingCapacity AS VARCHAR(10))
                    + ' seater '
                    +
                    CASE
                        WHEN BV.IsAC = 1 THEN 'AC Cab'
                        WHEN BV.IsAC = 0 THEN 'Non-AC Cab'
                        ELSE 'Cab'
                    END
            END AS VehicleDescription,

            -- Dynamic fuel type
            BV.FuelTypeName AS FuelType,

            -- This vehicle's fuel type / AC, and the options of its vendor + category
            BV.FuelTypeId,
            CAST(BV.IsAC AS BIT) AS IsAC,
            CardOptions.FuelTypeOptionList,
            CardOptions.ACOptionList,

            CAST(NULL AS DECIMAL(18,2)) AS DiscountPercentage,

            Pricing.OriginalAmount,

            CAST(NULL AS DECIMAL(18,2)) AS DiscountedAmount,

            CASE
                WHEN @UseLocal = 1
                    OR PackageCheck.PackageStatus = 'Applied'
                    THEN LocalRate.GSTPercentage
                ELSE Rate.GSTPercentage
            END AS GSTPercentage,

            GstCalc.GSTAmount,

            CASE
                WHEN @UseLocal = 1
                    OR PackageCheck.PackageStatus = 'Applied'
                    THEN LocalRate.Kms
                WHEN @UseTripMode = 1
                    THEN TripDist.IncludedKm
                ELSE Rate.MinimumKM
            END AS IncludedKilometres,

            Rate.ExtraKMRate AS PostLimitChargePerKM,
            Rate.Remarks AS Inclusions,

            CASE
                WHEN BV.IsBooked = 1
                    OR BV.IsSectorValid = 0
                    OR
                    (
                        @UseTripMode = 1
                        AND YardInfo.YardId IS NULL
                    )
                THEN 'Unavailable'
                ELSE 'Available'
            END AS AvailabilityStatus,

            CASE
                WHEN BV.IsBooked = 1
                    AND BV.NextAvailableDate IS NOT NULL
                THEN
                    'Available from '
                    + CONVERT(VARCHAR(10), BV.NextAvailableDate, 105)
                ELSE NULL
            END AS AvailableFrom,

            CASE
                WHEN @UseTripMode = 1 THEN @Mode
            END AS TripMode,

            CASE
                WHEN @Mode IN ('Oneway', 'Airport') THEN @RateAlgorithm
                ELSE NULL
            END AS RateAlgorithm,

            YardInfo.YardId,
            YardInfo.YardName,
            YardInfo.ToPickupKm AS YardToPickupKm,

            CASE
                WHEN @UseTripMode = 0 THEN NULL
                WHEN YardInfo.YardId IS NULL THEN 'YardDistanceMissing'
                ELSE 'OK'
            END AS YardDistanceStatus,

            CASE
                WHEN @UseTripMode = 1 THEN @Km
            END AS CustomerJourneyKm,

            CAST(TripDist.TotalKm AS DECIMAL(18,2)) AS TotalCalculatedKm,

            CASE
                WHEN @UseTripMode = 1 THEN DayCalc.BilledDays
            END AS BilledDays,

            CAST
            (
                CASE
                    WHEN PackageCheck.PackageStatus = 'Applied'
                    THEN 0
                    ELSE TripExtra.ExtraKm
                END
                AS DECIMAL(18,2)
            ) AS ExtraKm,

            CAST
            (
                CASE
                    WHEN PackageCheck.PackageStatus = 'Applied'
                    THEN 0
                    WHEN @Mode IN ('Oneway', 'Airport')
                    THEN FareCalc.ExtraFareAmount
                    ELSE TripExtra.ExtraKm * ISNULL(Rate.ExtraKMRate, 0)
                END
                AS DECIMAL(18,2)
            ) AS ExtraKmAmount,

            AirportInfo.AirportCharges,
            PlatformCalc.PlatformAmount,

            CASE
                WHEN (@UseTripMode = 1 OR @UseLocal = 1)
                    AND Pricing.OriginalAmount IS NOT NULL
                THEN CAST
                (
                    Pricing.OriginalAmount
                    + ISNULL(GstCalc.GSTAmount, 0)
                    + ISNULL(PlatformCalc.PlatformAmount, 0)
                    AS DECIMAL(18,2)
                )
                ELSE NULL
            END AS FinalFare,

            CASE
                WHEN (@UseTripMode = 1 OR @UseLocal = 1)
                    AND Pricing.OriginalAmount IS NOT NULL
                THEN CAST
                (
                    (
                        Pricing.OriginalAmount
                        + ISNULL(GstCalc.GSTAmount, 0)
                        + ISNULL(PlatformCalc.PlatformAmount, 0)
                    ) / 2.0
                    AS DECIMAL(18,2)
                )
                ELSE NULL
            END AS HalfPayAmount,

            -- Package columns: only filled for a Local listing or when the automatic selection applied a package
            -- (LocalRate is NULL otherwise), so the UI hides the package when none is eligible.
            LocalRate.LocalPackageId AS LocalPackageId,
            LocalRate.PackageName AS PackageName,
            LocalRate.Hours AS PackageHours,
            LocalRate.Kms AS PackageKms,

            CASE
                WHEN LocalRate.LocalPackageId IS NOT NULL
                THEN CAST(CAST(LocalRate.Hours AS FLOAT) AS VARCHAR(20))
                     + ' hrs | '
                     + CAST(CAST(LocalRate.Kms AS FLOAT) AS VARCHAR(20))
                     + ' km'
            END AS PackageLabel,

            LocalRate.Rate AS PackageRate,
            LocalRate.RateIncGST AS PackageRateIncGST,

            PackageCheck.PackageStatus AS PackageStatus

        FROM BaseVehicles BV

        OUTER APPLY
        (
            SELECT @Km AS DistanceInKm
        ) DistanceInfo

        ------------------------------------------------
        -- Fuel type / AC options of the card
        --      (all eligible vehicles of the same vendor + category,
        --       ignoring the fuel / AC selection)
        --      FuelTypeOptionList = 'FuelTypeId:FuelTypeName|...'
        --      ACOptionList       = '1|0'  (1 = AC, 0 = Non-AC)
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                STUFF
                (
                    (
                        SELECT
                            '|' + CAST(F.FuelTypeId AS VARCHAR(10))
                            + ':' + F.FuelTypeName
                        FROM
                        (
                            SELECT DISTINCT
                                EV.FuelTypeId,
                                LTRIM(RTRIM(EV.FuelTypeName)) AS FuelTypeName
                            FROM EligibleVehicles EV
                            WHERE EV.VendorId = BV.VendorId
                              AND EV.VehicleCategoryId = BV.VehicleCategoryId
                              AND EV.FuelTypeId IS NOT NULL
                              AND NULLIF(LTRIM(RTRIM(EV.FuelTypeName)), '') IS NOT NULL
                        ) F
                        ORDER BY F.FuelTypeName, F.FuelTypeId
                        FOR XML PATH(''), TYPE
                    ).value('.', 'NVARCHAR(MAX)'),
                    1,
                    1,
                    ''
                ) AS FuelTypeOptionList,

                STUFF
                (
                    (
                        SELECT
                            '|' + CAST(A.IsAC AS VARCHAR(1))
                        FROM
                        (
                            SELECT DISTINCT
                                CAST(EV.IsAC AS INT) AS IsAC
                            FROM EligibleVehicles EV
                            WHERE EV.VendorId = BV.VendorId
                              AND EV.VehicleCategoryId = BV.VehicleCategoryId
                              AND EV.IsAC IS NOT NULL
                        ) A
                        ORDER BY A.IsAC DESC
                        FOR XML PATH(''), TYPE
                    ).value('.', 'NVARCHAR(MAX)'),
                    1,
                    1,
                    ''
                ) AS ACOptionList
        ) CardOptions

        ------------------------------------------------
        -- Sector-specific Rate Details
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT TOP 1
                RD.RateDetailId,
                RD.SectorId,
                RD.MinimumKM,
                RD.MinimumKMRate,
                RD.ExtraKMRate,
                RD.GSTPercentage,
                RD.Remarks

            FROM TransportVendorRateDetails RD

            WHERE
                RD.VendorId = BV.VendorId
                AND RD.VehicleCategoryId = BV.VehicleCategoryId
                AND RD.SectorId = BV.AreaOfOperation
                AND RD.IsActive = 1
                AND
                (
                    (
                        RD.ContractFromDate <= @AvailabilityToDate
                        AND RD.ContractToDate >= @AvailabilityFromDate
                    )
                    OR RD.ContractFromDate IS NULL
                )

            ORDER BY
                CASE
                    WHEN RD.ContractFromDate IS NOT NULL THEN 0
                    ELSE 1
                END,
                RD.ContractFromDate DESC,
                RD.RateDetailId DESC
        ) Rate

        ------------------------------------------------
        -- Legacy Fare
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CAST
                (
                    CASE
                        WHEN Rate.MinimumKMRate IS NULL THEN NULL

                        WHEN ISNULL(DistanceInfo.DistanceInKm, 0)
                             <= ISNULL(Rate.MinimumKM, 0)
                        THEN Rate.MinimumKMRate

                        ELSE
                            Rate.MinimumKMRate
                            +
                            (
                                DistanceInfo.DistanceInKm
                                - Rate.MinimumKM
                            ) * ISNULL(Rate.ExtraKMRate, 0)
                    END
                    AS DECIMAL(18,2)
                ) AS VehicleRate
        ) PriceInfo

        ------------------------------------------------
        -- Yard Details
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT TOP 1
                Y.YardId,
                Y.YardName,
                YD.ToPickupKm,
                YD.ToDropKm

            FROM TransportVendorYard Y

            INNER JOIN @YardDist YD
                ON YD.YardId = Y.YardId

            WHERE
                @UseTripMode = 1
                AND Y.VendorId = BV.VendorId
                AND Y.IsActive = 1
                AND
                (
                    Y.SectorId IS NULL
                    OR Y.SectorId = BV.AreaOfOperation
                )
                AND YD.ToPickupKm IS NOT NULL

                -- Require actual Drop -> Yard distance
                -- for 150% and 200% algorithms.
                AND
                (
                    @ReturnFactor = 0
                    OR
                    (
                        YD.ToDropKm IS NOT NULL
                        AND YD.ToDropKm > 0
                    )
                )

            ORDER BY
                CASE
                    WHEN Y.SectorId = BV.AreaOfOperation THEN 0
                    ELSE 1
                END,
                YD.ToPickupKm,
                Y.YardId
        ) YardInfo

        ------------------------------------------------
        -- Billing Days
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN @UseTripMode = 1
                         AND @Mode = 'RoundTrip'
                    THEN @Days
                    ELSE 1
                END AS BilledDays,

                CAST(ISNULL(Rate.MinimumKM, 0) AS DECIMAL(18,2))
                    AS MinKmPerDay,

                YardInfo.ToPickupKm + @Km AS FirstDayKm,

                @Km + YardInfo.ToPickupKm AS LastDayKm
        ) DayCalc

        ------------------------------------------------
        -- Total Calculated Distance
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CAST
                (
                    CASE
                        WHEN @UseTripMode = 0
                            OR YardInfo.YardId IS NULL
                        THEN NULL

                        WHEN @Mode IN ('Oneway', 'Airport')
                        THEN
                            YardInfo.ToPickupKm
                            + @Km
                            + (
                                @ReturnFactor
                                * ISNULL(YardInfo.ToDropKm, 0)
                              )

                        WHEN @Mode = 'RoundTrip'
                             AND @Days <= 1
                        THEN
                            YardInfo.ToPickupKm
                            + (2 * @Km)
                            + YardInfo.ToPickupKm

                        WHEN @Mode = 'RoundTrip'
                        THEN
                            CASE
                                WHEN DayCalc.FirstDayKm > DayCalc.MinKmPerDay
                                THEN DayCalc.FirstDayKm
                                ELSE DayCalc.MinKmPerDay
                            END
                            + (@Days - 2) * DayCalc.MinKmPerDay
                            +
                            CASE
                                WHEN DayCalc.LastDayKm > DayCalc.MinKmPerDay
                                THEN DayCalc.LastDayKm
                                ELSE DayCalc.MinKmPerDay
                            END
                    END
                    AS DECIMAL(18,2)
                ) AS TotalKm,

                DayCalc.MinKmPerDay * DayCalc.BilledDays AS IncludedKm
        ) TripDist

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN TripDist.TotalKm IS NULL THEN NULL
                    WHEN TripDist.TotalKm > TripDist.IncludedKm
                    THEN TripDist.TotalKm - TripDist.IncludedKm
                    ELSE 0
                END AS ExtraKm
        ) TripExtra

        ------------------------------------------------
        -- Fare Calculation
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CAST
                (
                    CASE
                        WHEN @Mode IN ('Oneway', 'Airport')
                        THEN
                            CASE
                                WHEN TripDist.TotalKm IS NULL
                                     OR Rate.MinimumKMRate IS NULL
                                THEN NULL

                                WHEN TripDist.TotalKm <= ISNULL(Rate.MinimumKM, 0)
                                THEN Rate.MinimumKMRate

                                ELSE
                                    Rate.MinimumKMRate
                                    +
                                    (
                                        TripDist.TotalKm
                                        - ISNULL(Rate.MinimumKM, 0)
                                    ) * ISNULL(Rate.ExtraKMRate, 0)
                            END

                        WHEN @Mode = 'RoundTrip'
                        THEN
                            (Rate.MinimumKMRate * DayCalc.BilledDays)
                            +
                            (
                                TripExtra.ExtraKm
                                * ISNULL(Rate.ExtraKMRate, 0)
                            )

                        ELSE NULL
                    END
                    AS DECIMAL(18,2)
                ) AS TripFare,

                CAST
                (
                    CASE
                        WHEN @Mode IN ('Oneway', 'Airport')
                        THEN
                            TripExtra.ExtraKm
                            * ISNULL(Rate.ExtraKMRate, 0)

                        WHEN @Mode = 'RoundTrip'
                        THEN
                            TripExtra.ExtraKm
                            * ISNULL(Rate.ExtraKMRate, 0)

                        ELSE NULL
                    END
                    AS DECIMAL(18,2)
                ) AS ExtraFareAmount
        ) FareCalc

        ------------------------------------------------
        -- Normal trip fare (the fare a package must beat)
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN TripDist.TotalKm IS NULL
                         OR Rate.MinimumKMRate IS NULL
                    THEN NULL

                    WHEN @Mode IN ('Oneway', 'Airport')
                    THEN FareCalc.TripFare

                    WHEN @Mode = 'RoundTrip'
                    THEN
                        Rate.MinimumKMRate * DayCalc.BilledDays
                        + TripExtra.ExtraKm * ISNULL(Rate.ExtraKMRate, 0)

                    ELSE NULL
                END AS NormalTripRate
        ) NormalFare

        ------------------------------------------------
        -- Local Package
        --   Local mode      : the selected package (latest active rate).
        --   Oneway/RoundTrip: AUTOMATIC selection - the cheapest ACTIVE package of the vendor + vehicle category whose
        --                     km limit covers TotalCalculatedKm and whose rate is lower than the normal trip fare.
        --                     No row (NULL) when none is eligible, so the package details are hidden.
        --   Only the latest ACTIVE rate row of each package is considered (older rows are history).
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT TOP 1
                LP.LocalPackageId,
                LP.PackageName,
                LP.Hours,
                LP.Kms,
                LR.Rate,
                LR.GSTPercentage,
                LR.RateIncGST

            FROM TransportVendorLocalPackageRate LR

            INNER JOIN LocalPackageMaster LP
                ON LP.LocalPackageId = LR.LocalPackageId

            WHERE
                LR.VendorId = BV.VendorId
                AND LR.VehicleCategoryId = BV.VehicleCategoryId
                AND LR.IsActive = 1
                AND LP.IsActive = 1
                AND LR.LocalPackageRateId =
                (
                    SELECT MAX(LR2.LocalPackageRateId)
                    FROM TransportVendorLocalPackageRate LR2
                    WHERE LR2.VendorId = LR.VendorId
                      AND LR2.VehicleCategoryId = LR.VehicleCategoryId
                      AND LR2.LocalPackageId = LR.LocalPackageId
                      AND LR2.IsActive = 1
                )
                AND
                (
                    (
                        @UseLocal = 1
                        AND LR.LocalPackageId = @LocalPackageId
                    )
                    OR
                    (
                        @UsePackage = 1
                        AND TripDist.TotalKm IS NOT NULL
                        AND NormalFare.NormalTripRate IS NOT NULL
                        AND LP.Kms > 0
                        AND LR.Rate > 0
                        AND LP.Kms >= TripDist.TotalKm
                        AND LR.Rate < NormalFare.NormalTripRate
                    )
                )

            ORDER BY
                LR.Rate ASC,
                LP.Kms ASC,
                LP.LocalPackageId ASC
        ) LocalRate

        ------------------------------------------------
        -- Package status (Oneway / RoundTrip)
        --   Applied        a package was selected and is the base fare
        --   Unavailable    the trip distance or normal fare is unknown
        --   NotConfigured  the vendor has no active package rate for this vehicle category
        --   KmsExceeded    no package covers the calculated km
        --   RateExceeded   packages cover the km but none is cheaper than the normal fare
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN @UsePackage = 0 THEN NULL
                    WHEN LocalRate.LocalPackageId IS NOT NULL THEN 'Applied'
                    WHEN TripDist.TotalKm IS NULL
                         OR NormalFare.NormalTripRate IS NULL THEN 'Unavailable'
                    WHEN NOT EXISTS
                         (
                             SELECT 1
                             FROM TransportVendorLocalPackageRate LR
                             INNER JOIN LocalPackageMaster LP
                                 ON LP.LocalPackageId = LR.LocalPackageId
                             WHERE LR.VendorId = BV.VendorId
                               AND LR.VehicleCategoryId = BV.VehicleCategoryId
                               AND LR.IsActive = 1
                               AND LP.IsActive = 1
                               AND LP.Kms > 0
                               AND LR.Rate > 0
                         ) THEN 'NotConfigured'
                    WHEN NOT EXISTS
                         (
                             SELECT 1
                             FROM TransportVendorLocalPackageRate LR
                             INNER JOIN LocalPackageMaster LP
                                 ON LP.LocalPackageId = LR.LocalPackageId
                             WHERE LR.VendorId = BV.VendorId
                               AND LR.VehicleCategoryId = BV.VehicleCategoryId
                               AND LR.IsActive = 1
                               AND LP.IsActive = 1
                               AND LP.Kms >= TripDist.TotalKm
                               AND LR.Rate > 0
                         ) THEN 'KmsExceeded'
                    ELSE 'RateExceeded'
                END AS PackageStatus
        ) PackageCheck

        ------------------------------------------------
        -- Airport Charges
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN @Mode = 'Airport'
                    THEN CAST(ISNULL(SUM(C.Amount), 0) AS DECIMAL(18,2))
                END AS AirportCharges

            FROM
            (
                SELECT
                    AC.Amount,

                    ROW_NUMBER() OVER
                    (
                        PARTITION BY AC.ChargeName
                        ORDER BY AC.SortOrder, AC.ChargeId
                    ) AS RowNum

                FROM TaxhiBEBrandAirportCharge AC

                WHERE
                    @Mode = 'Airport'
                    AND AC.VendorId = BV.VendorId
                    AND AC.VehicleBrandId = BV.VehicleBrandId
                    AND AC.AirportTerminalId = @AirportTerminalId
                    AND AC.IsActive = 1
            ) C
            WHERE C.RowNum = 1
        ) AirportInfo

        ------------------------------------------------
        -- Distance Fare
        --   The package rate replaces the normal trip fare once; it is never added on top of it.
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CAST
                (
                    CASE
                        WHEN @UseLocal = 1
                        THEN LocalRate.Rate

                        WHEN PackageCheck.PackageStatus = 'Applied'
                        THEN LocalRate.Rate

                        WHEN @UseTripMode = 0
                        THEN PriceInfo.VehicleRate

                        WHEN TripDist.TotalKm IS NULL
                             OR Rate.MinimumKMRate IS NULL
                        THEN NULL

                        WHEN @Mode IN ('Oneway', 'Airport')
                        THEN
                            FareCalc.TripFare
                            + CASE
                                  WHEN @Mode = 'Airport'
                                  THEN ISNULL(AirportInfo.AirportCharges, 0)
                                  ELSE 0
                              END

                        WHEN @Mode = 'RoundTrip'
                        THEN
                            Rate.MinimumKMRate * DayCalc.BilledDays
                            + TripExtra.ExtraKm * ISNULL(Rate.ExtraKMRate, 0)

                        ELSE NULL
                    END
                    AS DECIMAL(18,2)
                ) AS OriginalAmount
        ) Pricing

        ------------------------------------------------
        -- GST
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN
                        (
                            @UseLocal = 1
                            OR PackageCheck.PackageStatus = 'Applied'
                        )
                        AND Pricing.OriginalAmount IS NOT NULL
                        AND LocalRate.GSTPercentage IS NOT NULL
                    THEN CAST
                    (
                        Pricing.OriginalAmount
                        * LocalRate.GSTPercentage
                        / 100.0
                        AS DECIMAL(18,2)
                    )

                    WHEN @UseLocal = 0
                         AND ISNULL(PackageCheck.PackageStatus, '') <> 'Applied'
                         AND Pricing.OriginalAmount IS NOT NULL
                         AND Rate.GSTPercentage IS NOT NULL
                    THEN CAST
                    (
                        Pricing.OriginalAmount
                        * Rate.GSTPercentage
                        / 100.0
                        AS DECIMAL(18,2)
                    )

                    ELSE NULL
                END AS GSTAmount
        ) GstCalc

        ------------------------------------------------
        -- Razorpay Platform Fee
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT
                CASE
                    WHEN Pricing.OriginalAmount IS NOT NULL
                    THEN CAST
                    (
                        ROUND
                        (
                            (
                                Pricing.OriginalAmount
                                + ISNULL(GstCalc.GSTAmount, 0)
                            ) * @RazorpayPlatformPercentage / 100.0,
                            2
                        )
                        AS DECIMAL(18,2)
                    )
                    ELSE NULL
                END AS PlatformAmount
        ) PlatformCalc

        ------------------------------------------------
        -- Image Details
        ------------------------------------------------

        OUTER APPLY
        (
            SELECT TOP 1
                COALESCE
                (
                    AD.SpiralDeskAttachmentPath,
                    AD.BannerImageLocationName,
                    AD.AttachmentName
                ) AS VehicleImageURL

            FROM AttachmentDetail AD

            WHERE AD.VehicleBrandId = BV.VehicleBrandId

            ORDER BY
                ISNULL(AD.IsDefault, 0) DESC,
                AD.AttachmentId DESC
        ) ImageInfo
    )

    ------------------------------------------------
    -- 6. Deduplicate and Save to Temporary Table
    --    (one vehicle per vendor + category; with a fuel / AC filter
    --     this is the best matching vehicle of that category)
    ------------------------------------------------

    SELECT
        VendorId,
        VehicleId,
        VehicleName,
        VehicleDetailsId,
        VehicleCategoryId,
        VehicleBrandId,
        VehicleImageURL,
        VehicleDescription,
        FuelType,
        FuelTypeId,
        IsAC,
        FuelTypeOptionList,
        ACOptionList,
        DistanceInKm,
        DiscountPercentage,
        OriginalAmount,
        DiscountedAmount,
        GSTPercentage,
        GSTAmount,
        IncludedKilometres,
        PostLimitChargePerKM,
        Inclusions,
        AvailabilityStatus,
        AvailableFrom,
        TripMode,
        RateAlgorithm,
        YardId,
        YardName,
        YardToPickupKm,
        YardDistanceStatus,
        CustomerJourneyKm,
        TotalCalculatedKm,
        BilledDays,
        ExtraKm,
        ExtraKmAmount,
        AirportCharges,
        PlatformAmount,
        FinalFare,
        HalfPayAmount,
        LocalPackageId,
        PackageName,
        PackageHours,
        PackageKms,
        PackageLabel,
        PackageRate,
        PackageRateIncGST,
        PackageStatus
    INTO #FilteredResults
    FROM
    (
        SELECT
            *,
            ROW_NUMBER() OVER
            (
                PARTITION BY VendorId, VehicleCategoryId
                ORDER BY
                    CASE
                        WHEN AvailabilityStatus = 'Available' THEN 0
                        ELSE 1
                    END,

                    CASE
                        WHEN FinalFare IS NULL THEN 1
                        ELSE 0
                    END,

                    FinalFare,

                    CASE
                        WHEN YardToPickupKm IS NULL THEN 1
                        ELSE 0
                    END,

                    YardToPickupKm,
                    VehicleDetailsId
            ) AS CategoryRank

        FROM
        (
            SELECT
                *,
                ROW_NUMBER() OVER
                (
                    PARTITION BY VendorId, VehicleDetailsId
                    ORDER BY
                        CASE
                            WHEN AvailabilityStatus = 'Available' THEN 0
                            ELSE 1
                        END
                ) AS RowNum

            FROM VehicleListing
        ) DistinctList

        WHERE
            DistinctList.RowNum = 1
            AND
            (
                @SearchKeyword IS NULL
                OR VehicleName LIKE @SearchKeyword
                OR VehicleDescription LIKE @SearchKeyword
                OR FuelType LIKE @SearchKeyword
            )
    ) Ranked
    -- Trip modes and a Local package listing show ONE card per vendor + vehicle category (the best available vehicle of
    -- that category). Without this a Local listing returned every physical vehicle of the category, i.e. identical
    -- cards (same price, seats, km, extra-km rate) repeated once per vehicle. Only the legacy listing (no mode, or Local
    -- without a package) still returns each vehicle.
    WHERE
        (@UseTripMode = 0 AND @UseLocal = 0)
        OR Ranked.CategoryRank = 1;

    ------------------------------------------------
    -- 7. Calculate Pagination Totals
    ------------------------------------------------

    SELECT
        @TotalRecords = COUNT_BIG(*)
    FROM #FilteredResults;

    SET @TotalPages =
        CASE
            WHEN @TotalRecords = 0 THEN 0
            ELSE CEILING
            (
                CAST(@TotalRecords AS DECIMAL(18,2))
                / @PageSize
            )
        END;

    ------------------------------------------------
    -- 8. Result Set 1: Vehicle Listing
    ------------------------------------------------

    SELECT
        P.*
    INTO #Page
    FROM
    (
        SELECT
            *,
            ROW_NUMBER() OVER
            (
                ORDER BY
                    CASE
                        WHEN AvailabilityStatus = 'Available' THEN 0
                        ELSE 1
                    END ASC,

                    CASE
                        WHEN @Recommended IS NOT NULL
                             AND OriginalAmount IS NULL
                        THEN 1
                        ELSE 0
                    END ASC,

                    CASE
                        WHEN @Recommended = 0 THEN OriginalAmount
                    END ASC,

                    CASE
                        WHEN @Recommended = 1 THEN OriginalAmount
                    END DESC,

                    VehicleName,
                    VendorId
            ) AS RowNumber

        FROM #FilteredResults
    ) P
    WHERE
        P.RowNumber > @StartRow
        AND P.RowNumber <= @StartRow + @PageSize;

    SELECT
        VendorId,
        VehicleId,
        VehicleName,
        VehicleDetailsId,
        VehicleCategoryId,
        VehicleBrandId,
        VehicleImageURL,
        VehicleDescription,
        FuelType,
        FuelTypeId,
        IsAC,
        FuelTypeOptionList,
        ACOptionList,
        DistanceInKm,
        DiscountPercentage,
        OriginalAmount,
        DiscountedAmount,
        GSTPercentage,
        GSTAmount,
        IncludedKilometres,
        PostLimitChargePerKM,
        Inclusions,
        AvailabilityStatus,
        AvailableFrom,
        TripMode,
        RateAlgorithm,
        YardId,
        YardName,
        YardToPickupKm,
        YardDistanceStatus,
        CustomerJourneyKm,
        TotalCalculatedKm,
        BilledDays,
        ExtraKm,
        ExtraKmAmount,
        AirportCharges,
        PlatformAmount,
        FinalFare,
        HalfPayAmount,
        LocalPackageId,
        PackageName,
        PackageHours,
        PackageKms,
        PackageLabel,
        PackageRate,
        PackageRateIncGST,
        PackageStatus
    FROM #Page
    ORDER BY RowNumber;

    ------------------------------------------------
    -- 9. Result Set 2: Pagination Information
    ------------------------------------------------

    SELECT
        @CurrentPage AS CurrentPage,
        @PageSize AS PageSize,
        @TotalRecords AS TotalRecords,
        @TotalPages AS TotalPages;

    ------------------------------------------------
    -- 10. Result Set 3: Airport Charge Breakdown
    ------------------------------------------------

    IF @Mode = 'Airport'
    BEGIN
        SELECT
            VendorId,
            VehicleBrandId,
            ChargeName,
            Amount,
            SortOrder
        FROM
        (
            SELECT
                AC.VendorId,
                AC.VehicleBrandId,
                AC.ChargeName,
                AC.Amount,
                AC.SortOrder,

                ROW_NUMBER() OVER
                (
                    PARTITION BY
                        AC.VendorId,
                        AC.VehicleBrandId,
                        AC.ChargeName
                    ORDER BY
                        AC.SortOrder,
                        AC.ChargeId
                ) AS RowNum

            FROM TaxhiBEBrandAirportCharge AC

            WHERE
                AC.AirportTerminalId = @AirportTerminalId
                AND AC.IsActive = 1
                AND EXISTS
                (
                    SELECT 1
                    FROM #Page PG
                    WHERE
                        PG.VendorId = AC.VendorId
                        AND PG.VehicleBrandId = AC.VehicleBrandId
                )
        ) X
        WHERE X.RowNum = 1
        ORDER BY
            VendorId,
            VehicleBrandId,
            SortOrder,
            ChargeName;
    END;

    ------------------------------------------------
    -- 11. Cleanup
    ------------------------------------------------

    DROP TABLE #Page;
    DROP TABLE #FilteredResults;

END;
GO
