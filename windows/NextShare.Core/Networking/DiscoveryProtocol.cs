using System.Text.Json;

namespace NextShare.Core.Networking;

public sealed record DiscoveryAnnouncement(string DeviceName, int Port, string Fingerprint);

public sealed record DiscoveryMessage(string Kind, string RequestId, string DeviceName, int Port, string Fingerprint);

public static class DiscoveryProtocol
{
    public const string ServiceName = "nextshare-discovery";
    public const int CurrentVersion = 1;
    public const int DefaultPort = 47654;

    public static byte[] CreateQuery(string requestId)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            service = ServiceName,
            version = CurrentVersion,
            kind = "query",
            requestId
        });
    }

    public static byte[] CreateAdvertisement(string requestId, DiscoveryAnnouncement announcement)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            service = ServiceName,
            version = CurrentVersion,
            kind = "advertisement",
            requestId,
            deviceName = announcement.DeviceName,
            port = announcement.Port,
            fingerprint = announcement.Fingerprint
        });
    }

    public static DiscoveryMessage? Decode(byte[] payload)
    {
        if (payload.Length == 0 || payload.Length > 4096)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.GetProperty("service").GetString() != ServiceName ||
                root.GetProperty("version").GetInt32() != CurrentVersion)
            {
                return null;
            }

            string? kind = root.GetProperty("kind").GetString();
            string? requestId = root.GetProperty("requestId").GetString();
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
            {
                return null;
            }

            if (kind == "query")
            {
                return new DiscoveryMessage(kind, requestId, string.Empty, 0, string.Empty);
            }

            if (kind != "advertisement")
            {
                return null;
            }

            string? deviceName = root.GetProperty("deviceName").GetString();
            int port = root.GetProperty("port").GetInt32();
            string? fingerprint = root.GetProperty("fingerprint").GetString();
            if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 128 || port is < 1 or > 65535 ||
                fingerprint is null || fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))
            {
                return null;
            }

            return new DiscoveryMessage(kind, requestId, deviceName, port, fingerprint.ToLowerInvariant());
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            return null;
        }
    }
}
