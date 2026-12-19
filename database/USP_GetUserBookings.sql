USE [MarvelAutomation]
GO
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

-- Adds VendorId and VendorContactNumber (TransportVendorMaster.ContactPersonMobile of the booking's own vendor) to result set 1.
-- Everything else is unchanged.
ALTER PROCEDURE [dbo].[USP_GetUserBookings]
    @UserId BIGINT,
    @Mode VARCHAR(20) = 'Upcoming',
    @CurrentPage INT = 1,
    @PageSize INT = 10,
    @CurrentDateTime DATETIME = NULL,
    @VendorId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
 
    BEGIN TRY
 
        DECLARE
            @Now DATETIME,
            @TotalRecords INT,
            @UpcomingCount INT,
            @CurrentCount INT,
            @HistoryCount INT,
            @StartRow BIGINT,
            @EndRow BIGINT,
            @ErrorMessage NVARCHAR(4000),
            @ErrorSeverity INT,
            @ErrorState INT;
 
        SET @Now = ISNULL(@CurrentDateTime, GETDATE());
 
        SET @TotalRecords = 0;
        SET @UpcomingCount = 0;
        SET @CurrentCount = 0;
        SET @HistoryCount = 0;
 
        SET @Mode = UPPER(
            LTRIM(RTRIM(ISNULL(@Mode, 'UPCOMING')))
        );
 
        IF @Mode NOT IN ('UPCOMING', 'CURRENT', 'HISTORY')
        BEGIN
            SET @Mode = 'UPCOMING';
        END;
 
        SET @CurrentPage =
            CASE
                WHEN ISNULL(@CurrentPage, 0) < 1 THEN 1
                ELSE @CurrentPage
            END;
 
        SET @PageSize =
            CASE
                WHEN ISNULL(@PageSize, 0) < 1 THEN 10
                WHEN @PageSize > 100 THEN 100
                ELSE @PageSize
            END;
 
        SET @StartRow =
            (CAST(@CurrentPage AS BIGINT) - 1)
            * @PageSize + 1;
 
        SET @EndRow =
            CAST(@CurrentPage AS BIGINT) * @PageSize;
 
        -- Temporary table for all user bookings
 
        CREATE TABLE #UserBookings
        (
            BookingId INT NOT NULL PRIMARY KEY,
            PickupDateTime DATETIME NOT NULL,
            IsUpcoming BIT NOT NULL,
            IsCurrent BIT NOT NULL,
            IsHistory BIT NOT NULL
        );
 
        INSERT INTO #UserBookings
        (
            BookingId,
            PickupDateTime,
            IsUpcoming,
            IsCurrent,
            IsHistory
        )
        SELECT
            b.BookingId,
            b.PickupDateTime,
 
            -- Upcoming
            CASE
                WHEN b.PickupDateTime > @Now
                 AND
                 (
                     b.BookingStatus = 'Confirmed'
                     OR
                     (
                         b.BookingStatus = 'Pending'
                         AND b.HoldExpiresAt > @Now
                     )
                 )
                THEN 1
                ELSE 0
            END,
 
            -- Current
            CASE
                WHEN b.BookingStatus IN
                     ('Confirmed', 'Ongoing', 'InProgress', 'Started')
                 AND b.PickupDateTime <= @Now
                 AND
                 ISNULL(
                     DATEADD(
                         DAY,
                         1,
                         CAST(b.DropDate AS DATETIME)
                     ),
                     DATEADD(HOUR, 12, b.PickupDateTime)
                 ) >= @Now
                THEN 1
                ELSE 0
            END,
 
            -- History
            CASE
                WHEN
                (
                    b.BookingStatus IN
                        ('Completed', 'Cancelled', 'Expired')
 
                    OR
                    (
                        b.BookingStatus = 'Pending'
                        AND b.HoldExpiresAt <= @Now
                    )
 
                    OR
                    (
                        b.BookingStatus NOT IN
                            ('Ongoing', 'InProgress', 'Started')
                        AND
                        ISNULL(
                            DATEADD(
                                DAY,
                                1,
                                CAST(b.DropDate AS DATETIME)
                            ),
                            DATEADD(HOUR, 12, b.PickupDateTime)
                        ) < @Now
                    )
                )
                THEN 1
                ELSE 0
            END
 
        FROM dbo.TaxHiBEBookings b
        WHERE b.UserId = @UserId
          AND
          (
              @VendorId IS NULL
              OR b.VendorId = @VendorId
          );
 
        -- Booking counts
 
        SELECT
            @UpcomingCount = COUNT(
                CASE WHEN IsUpcoming = 1 THEN 1 END
            ),
            @CurrentCount = COUNT(
                CASE WHEN IsCurrent = 1 THEN 1 END
            ),
            @HistoryCount = COUNT(
                CASE WHEN IsHistory = 1 THEN 1 END
            )
        FROM #UserBookings;
 
        -- Filtered bookings
 
        CREATE TABLE #FilteredBookings
        (
            BookingId INT NOT NULL,
            PickupDateTime DATETIME NOT NULL,
 
            CONSTRAINT PK_FilteredBookings
                PRIMARY KEY CLUSTERED
                (
                    PickupDateTime,
                    BookingId
                )
        );
 
        INSERT INTO #FilteredBookings
        (
            BookingId,
            PickupDateTime
        )
        SELECT
            BookingId,
            PickupDateTime
        FROM #UserBookings
        WHERE
            (
                @Mode = 'UPCOMING'
                AND IsUpcoming = 1
            )
            OR
            (
                @Mode = 'CURRENT'
                AND IsCurrent = 1
            )
            OR
            (
                @Mode = 'HISTORY'
                AND IsHistory = 1
            );
 
        SET @TotalRecords = @@ROWCOUNT;
 
        -- RESULT SET 1: Paginated Booking Details
        -- ROW_NUMBER replaces OFFSET / FETCH NEXT
 
        SELECT
            b.BookingId,
            b.BookingNo,
            b.BookingStatus,
 
            -- Date and Time
            b.PickupDateTime,
            b.DropDate,
 
            -- Trip and Route
            b.TripType,
            b.Route,
            b.PickupLocation,
            b.DropLocation,
 
            -- Vehicle Information
            b.VehicleId,
            b.VehicleDetailsId,
            b.VehicleName,

            -- Vendor
            b.VendorId,
            NULLIF(LTRIM(RTRIM(vm.ContactPersonMobile)), '') AS VendorContactNumber,
 
            -- Fare and Payment Summary
            b.TotalFare AS BookingAmount,
 
            ISNULL(ps.AdvancePaidAmount, 0)
                AS AdvancePaidAmount,
 
            b.TotalFare -
                ISNULL(ps.AdvancePaidAmount, 0)
                AS BalanceDueAmount,
 
            -- UI Action Flags
            CAST(
                CASE
                    WHEN @Mode = 'UPCOMING'
                     AND b.BookingStatus IN ('Confirmed', 'Pending')
                    THEN 1
                    ELSE 0
                END AS BIT
            ) AS CanCancel,
 
            CAST(
                CASE
                    WHEN @Mode = 'UPCOMING'
                     AND b.BookingStatus = 'Confirmed'
                    THEN 1
                    ELSE 0
                END AS BIT
            ) AS CanEdit
 
        FROM
        (
            SELECT
                pg.BookingId,
                pg.PickupDateTime
            FROM
            (
                SELECT
                    BookingId,
                    PickupDateTime,
 
                    ROW_NUMBER() OVER
                    (
                        ORDER BY
                            CASE
                                WHEN @Mode = 'HISTORY'
                                THEN PickupDateTime
                            END DESC,
 
                            CASE
                                WHEN @Mode <> 'HISTORY'
                                THEN PickupDateTime
                            END ASC,
 
                            BookingId ASC
                    ) AS RowNum
 
                FROM #FilteredBookings
 
            ) pg
            WHERE pg.RowNum BETWEEN @StartRow AND @EndRow
 
        ) pg
 
        INNER JOIN dbo.TaxHiBEBookings b
            ON b.BookingId = pg.BookingId

        LEFT JOIN dbo.TransportVendorMaster vm
            ON vm.VendorId = b.VendorId
 
        OUTER APPLY
        (
            SELECT
                SUM(p.PaymentAmount) AS AdvancePaidAmount
            FROM dbo.TaxHiBEBookingPayments p
            WHERE p.BookingId = b.BookingId
              AND p.PaymentStatus = 'Success'
        ) ps
 
        ORDER BY
            CASE
                WHEN @Mode = 'HISTORY'
                THEN pg.PickupDateTime
            END DESC,
 
            CASE
                WHEN @Mode <> 'HISTORY'
                THEN pg.PickupDateTime
            END ASC,
 
            pg.BookingId ASC;
 
        -- RESULT SET 2: Pagination Metadata
 
        SELECT
            @Mode AS Mode,
            @CurrentPage AS CurrentPage,
            @PageSize AS PageSize,
            @TotalRecords AS TotalRecords,
 
            CAST(
                CEILING(
                    @TotalRecords /
                    CAST(@PageSize AS DECIMAL(18,2))
                ) AS INT
            ) AS TotalPages;
 
        -- RESULT SET 3: Booking Tab Counts
 
        SELECT
            @UpcomingCount AS UpcomingCount,
            @CurrentCount AS CurrentCount,
            @HistoryCount AS HistoryCount;
 
        DROP TABLE #FilteredBookings;
        DROP TABLE #UserBookings;
 
    END TRY
 
    BEGIN CATCH
 
        IF OBJECT_ID('tempdb..#FilteredBookings') IS NOT NULL
            DROP TABLE #FilteredBookings;
 
        IF OBJECT_ID('tempdb..#UserBookings') IS NOT NULL
            DROP TABLE #UserBookings;
 
        SELECT
            @ErrorMessage = ERROR_MESSAGE(),
            @ErrorSeverity = ERROR_SEVERITY(),
            @ErrorState = ERROR_STATE();
 
        RAISERROR(
            @ErrorMessage,
            @ErrorSeverity,
            @ErrorState
        );
 
        RETURN;
 
    END CATCH
 
END


GO
