using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Reads <c>clientRequestId</c> into the Guid used by the idempotency check (DB column / stored procedure stay UNIQUEIDENTIFIER).
/// A standard GUID is used as-is. A legacy non-GUID token (e.g. "1796084201346-8n97fuahp23" from older frontend builds)
/// is mapped to a deterministic GUID, so the same token always identifies the same booking attempt and retries stay idempotent.
/// Null/blank becomes Guid.Empty, which the booking validation rejects with a clear message.
/// </summary>
public sealed class ClientRequestIdJsonConverter : JsonConverter<Guid>
{
    private const int MaxLegacyLength = 64;

    public override bool HandleNull => true;

    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return Guid.Empty;

        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("clientRequestId must be a string.");

        var value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
            return Guid.Empty;

        value = value.Trim();
        if (Guid.TryParse(value, out var guid))
            return guid;

        if (value.Length > MaxLegacyLength || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new JsonException("clientRequestId must be a valid GUID.");

        return FromLegacyToken(value);
    }

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);

    private static Guid FromLegacyToken(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("taxhi:clientRequestId:" + token));
        return new Guid(hash.AsSpan(0, 16));
    }
}
