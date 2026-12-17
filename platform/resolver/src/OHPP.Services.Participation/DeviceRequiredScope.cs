namespace OHPP.Services.Participation;

public sealed class DeviceRequiredScope
{
    public string AppId { get; init; } = "";
    public string Category { get; init; } = "";
    public bool AllowCli { get; init; }
}
