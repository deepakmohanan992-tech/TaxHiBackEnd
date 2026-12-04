/*
  PlatformAmount migration (SQL Server 2008 compatible, re-runnable).

  Adds dbo.TaxHiBEBookings.PlatformAmount DECIMAL(18,2) NOT NULL DEFAULT 0.
  Existing bookings get 0 (they were created without a platform fee); new bookings store the value passed by the API.

  Run order
    1. This script (the column).
    2. database/AvailableCabListing_TripMode.sql   -> ALTER PROCEDURE dbo.USP_GetAvailableCabListing   (new @RazirpayPlatformpercentage, new PlatformAmount column, FinalFare includes it)
    3. database/USP_SaveBookingPayment_TripCode.sql -> ALTER PROCEDURE dbo.USP_SaveBookingPayment        (new @PlatformAmount, saved into the column)
    4. Deploy the API (it now always sends @RazirpayPlatformpercentage and @PlatformAmount, so steps 1-3 must be done first).

  Rollback (only if no booking has a non-zero platform fee you need to keep):
    ALTER TABLE dbo.TaxHiBEBookings DROP CONSTRAINT DF_TaxHiBEBookings_PlatformAmount;
    ALTER TABLE dbo.TaxHiBEBookings DROP COLUMN PlatformAmount;
  (re-deploy the previous versions of the two procedures first).
*/
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF COL_LENGTH('dbo.TaxHiBEBookings', 'PlatformAmount') IS NULL
BEGIN
    ALTER TABLE dbo.TaxHiBEBookings
        ADD PlatformAmount DECIMAL(18,2) NOT NULL
            CONSTRAINT DF_TaxHiBEBookings_PlatformAmount DEFAULT (0);
END
GO
