using System.Text.Json;

namespace TaxHi.Infrastructure.Common;

/// <summary>
/// Chatico can answer HTTP 200 with an error in the JSON body (bad signature, expired token, unapproved template, ...).
/// This spots that so such a send is logged as a failure instead of "accepted".
/// </summary>
public static class GatewayResponse
{
    public static bool IndicatesFailure(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var name = property.Name.ToLowerInvariant();
                var value = property.Value;
                if (name is "success" or "ok" && value.ValueKind == JsonValueKind.False) return true;
                if (name is "status" or "result" && value.ValueKind == JsonValueKind.String
                    && value.GetString()!.Trim().ToLowerInvariant() is "error" or "failed" or "failure" or "fail" or "false" or "unauthorized" or "invalid")
                    return true;
                if (name is "error" or "errors" && value.ValueKind is JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array
                    && value.ToString().Length > 0 && value.ToString() != "[]")
                    return true;
            }
        }
        catch (JsonException)
        {
            // Not JSON (plain-text acknowledgements): judged by the HTTP status alone.
        }
        return false;
    }
}
