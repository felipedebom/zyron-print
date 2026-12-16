namespace Zyron.Print.Models;

public sealed class DeviceCredential
{
    public Guid DeviceId { get; set; }
    public Guid RestaurantId { get; set; }
    public string RestaurantName { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset PairedAt { get; set; }

    internal PairingId Pairing => new(DeviceId, RestaurantId, PairedAt);
}

internal readonly record struct PairingId(Guid DeviceId, Guid RestaurantId, DateTimeOffset PairedAt);
