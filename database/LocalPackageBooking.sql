/*
  Local package on bookings (Oneway / RoundTrip package selection).  SQL Server 2008 compatible and re-runnable.

  No new table. The package master data already lives in dbo.LocalPackageMaster / dbo.TransportVendorLocalPackageRate;
  a booking only remembers WHICH package it was made with:
      dbo.TaxHiBEBookings.LocalPackageId INT NULL      (NULL for bookings made without a package: existing bookings are unaffected)
  Package name, hours and kms are read from dbo.LocalPackageMaster; the package rate is the booking's own BaseFare
  (a package booking is only accepted when BaseFare equals the package rate).

  Procedures (additive; no existing procedure is changed):
    dbo.USP_GetLocalPackageRate      authoritative package + rate for a vendor and vehicle category (validation source)
    dbo.USP_SaveBookingLocalPackage  stores the validated LocalPackageId on a booking
    dbo.USP_GetBookingLocalPackages  package of one or more bookings (booking list / confirmation responses)
*/
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF COL_LENGTH('dbo.TaxHiBEBookings', 'LocalPackageId') IS NULL
    ALTER TABLE dbo.TaxHiBEBookings ADD LocalPackageId INT NULL;
GO

IF OBJECT_ID('dbo.USP_GetLocalPackageRate', 'P') IS NULL
    EXEC('CREATE PROCEDURE dbo.USP_GetLocalPackageRate AS RETURN 0');
GO

/*
  One row. Status:
    Valid             active package with an active rate for the vendor + vehicle category
    PackageNotFound   no such LocalPackageId
    PackageInactive   the package exists but is not active
    RateNotConfigured the vendor has no rate for this package and vehicle category
    RateInactive      rates exist for it, but none is active
  The package columns are filled whenever the package exists; the rate columns only when Status = 'Valid'.
*/
ALTER PROCEDURE dbo.USP_GetLocalPackageRate
    @VendorId          INT,
    @VehicleCategoryId INT,
    @LocalPackageId    INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @RateId INT =
    (
        SELECT TOP 1 R.LocalPackageRateId
        FROM dbo.TransportVendorLocalPackageRate R
        WHERE R.VendorId = @VendorId
          AND R.VehicleCategoryId = @VehicleCategoryId
          AND R.LocalPackageId = @LocalPackageId
          AND R.IsActive = 1
        ORDER BY R.LocalPackageRateId DESC
    );

    SELECT
        CASE
            WHEN P.LocalPackageId IS NULL THEN 'PackageNotFound'
            WHEN P.IsActive = 0 THEN 'PackageInactive'
            WHEN @RateId IS NOT NULL THEN 'Valid'
            WHEN EXISTS
                 (
                     SELECT 1 FROM dbo.TransportVendorLocalPackageRate R
                     WHERE R.VendorId = @VendorId
                       AND R.VehicleCategoryId = @VehicleCategoryId
                       AND R.LocalPackageId = @LocalPackageId
                 ) THEN 'RateInactive'
            ELSE 'RateNotConfigured'
        END AS Status,
        P.LocalPackageId,
        P.PackageName,
        P.Hours AS PackageHours,
        P.Kms AS PackageKms,
        RT.Rate AS PackageRate,
        RT.GSTPercentage,
        RT.RateIncGST
    FROM (SELECT @LocalPackageId AS LocalPackageId) X
    LEFT JOIN dbo.LocalPackageMaster P
        ON P.LocalPackageId = X.LocalPackageId
    LEFT JOIN dbo.TransportVendorLocalPackageRate RT
        ON RT.LocalPackageRateId = @RateId;
END
GO

IF OBJECT_ID('dbo.USP_SaveBookingLocalPackage', 'P') IS NULL
    EXEC('CREATE PROCEDURE dbo.USP_SaveBookingLocalPackage AS RETURN 0');
GO

ALTER PROCEDURE dbo.USP_SaveBookingLocalPackage
    @BookingId      INT,
    @LocalPackageId INT
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.TaxHiBEBookings
    SET LocalPackageId = @LocalPackageId
    WHERE BookingId = @BookingId;

    IF @@ROWCOUNT = 0
        RAISERROR('Booking not found.', 16, 1);
END
GO

IF OBJECT_ID('dbo.USP_GetBookingLocalPackages', 'P') IS NULL
    EXEC('CREATE PROCEDURE dbo.USP_GetBookingLocalPackages AS RETURN 0');
GO

/* @BookingIds: comma separated booking ids. Only bookings that have a package are returned. PackageRate = the booking's BaseFare. */
ALTER PROCEDURE dbo.USP_GetBookingLocalPackages
    @BookingIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Xml XML = CAST('<x>' + REPLACE(ISNULL(@BookingIds, ''), ',', '</x><x>') + '</x>' AS XML);

    SELECT
        B.BookingId,
        B.LocalPackageId,
        P.PackageName,
        P.Hours AS PackageHours,
        P.Kms AS PackageKms,
        B.BaseFare AS PackageRate
    FROM dbo.TaxHiBEBookings B
    INNER JOIN dbo.LocalPackageMaster P
        ON P.LocalPackageId = B.LocalPackageId
    WHERE B.LocalPackageId IS NOT NULL
      AND B.BookingId IN
          (
              SELECT CAST(V.Id AS INT)
              FROM @Xml.nodes('/x') AS T(N)
              CROSS APPLY (SELECT LTRIM(RTRIM(N.value('.', 'VARCHAR(20)'))) AS Id) V
              WHERE V.Id <> '' AND V.Id NOT LIKE '%[^0-9]%' AND LEN(V.Id) <= 9
          );
END
GO
