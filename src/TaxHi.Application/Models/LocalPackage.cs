namespace TaxHi.Application.Models;

/// <summary>A row returned by USP_GetLocalPackages.</summary>
public sealed class LocalPackage
{
    public int LocalPackageId { get; set; }
    public string PackageName { get; set; } = string.Empty;
}
