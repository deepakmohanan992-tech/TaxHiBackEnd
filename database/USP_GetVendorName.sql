-- Vendor name, logo file and contact number for GET api/lookup/vendor.
-- VendorContactNumber is TransportVendorMaster.ContactPersonMobile, the same number USP_GetUserBookings returns.
CREATE OR ALTER PROCEDURE [dbo].[USP_GetVendorName]
    @VendorId INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT V.VendorId, V.VendorName, C.LogFileName,
           NULLIF(LTRIM(RTRIM(V.ContactPersonMobile)), '') AS VendorContactNumber
    FROM dbo.TransportVendorMaster V
    OUTER APPLY
    (
        SELECT TOP (1) NULLIF(LTRIM(RTRIM(BC.LogoFileName)), '') AS LogFileName
        FROM dbo.TaxhiBEVendorConfig BC
        WHERE BC.VendorId = V.VendorId
        ORDER BY CASE WHEN NULLIF(LTRIM(RTRIM(BC.LogoFileName)), '') IS NULL THEN 1 ELSE 0 END
    ) C
    WHERE V.VendorId = @VendorId;
END;
GO
