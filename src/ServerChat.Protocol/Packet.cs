using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerChat.Protocol;

/// <summary>Id identifies a request, its response, or an unsolicited event.</summary>
public sealed record Packet(
    [property: JsonRequired] int Version,
    [property: JsonRequired] PacketKind Kind,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] JsonElement Payload)
{
    public static Packet Create<T>(PacketKind kind, T payload, Guid? id = null) =>
        new(ProtocolLimits.Version, kind, id ?? Guid.NewGuid(),
            JsonSerializer.SerializeToElement(payload, PacketJson.Options));

    public T ReadPayload<T>()
    {
        try
        {
            return Payload.Deserialize<T>(PacketJson.Options)
                ?? throw new ProtocolException("Содержимое пакета отсутствует.");
        }
        catch (JsonException exception)
        {
            throw new ProtocolException("Некорректное содержимое пакета.", exception);
        }
    }
}

internal static class PacketJson
{
    internal static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            // TCP JSON is never embedded in HTML. Keep '+' in base64 as one byte.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = false,
            MaxDepth = 32,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true
        };
        options.Converters.Add(new JsonStringEnumConverter<PacketKind>(allowIntegerValues: false));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
