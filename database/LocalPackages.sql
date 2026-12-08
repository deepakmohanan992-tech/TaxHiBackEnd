/*
  Active local packages offered by a vendor. Additive and re-runnable; changes no table
  and no existing procedure.

    dbo.USP_GetLocalPackages @VendorId
      result set: LocalPackageId, PackageName   (ordered by LocalPackageMaster.SortOrder)

  ASSUMED SCHEMA (adjust if your database differs; none of these is defined elsewhere in this repo):
    dbo.LocalPackageMaster:             LocalPackageId, PackageName, SortOrder, IsActive
    dbo.TransportVendorLocalPackageRate: VendorId, LocalPackageId, IsActive
*/
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

CREATE OR ALTER PROCEDURE dbo.USP_GetLocalPackages
    @VendorId INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT LP.LocalPackageId, LP.PackageName
    FROM dbo.LocalPackageMaster LP
    WHERE LP.IsActive = 1
      AND EXISTS
      (
          SELECT 1
          FROM dbo.TransportVendorLocalPackageRate R
          WHERE R.LocalPackageId = LP.LocalPackageId
            AND R.VendorId = @VendorId
            AND R.IsActive = 1
      )
    ORDER BY LP.SortOrder, LP.LocalPackageId;
END;
GO
