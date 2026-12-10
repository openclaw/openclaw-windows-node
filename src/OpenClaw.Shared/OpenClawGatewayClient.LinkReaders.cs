using System.Text.Json;

namespace OpenClaw.Shared;

public partial class OpenClawGatewayClient
{
    private ControlUiLinkReaderDescriptor[] _advertisedControlUiLinkReaders = [];

    /// <summary>Validated link readers advertised by the current Gateway hello.</summary>
    public IReadOnlyList<ControlUiLinkReaderDescriptor> AdvertisedControlUiLinkReaders =>
        Array.AsReadOnly(Volatile.Read(ref _advertisedControlUiLinkReaders));

    private void CaptureControlUiLinkReaders(JsonElement hello) =>
        Volatile.Write(ref _advertisedControlUiLinkReaders,
            ControlUiLinkReaderAdvertisement.Parse(hello).ToArray());

    private void ReplaceControlUiLinkReaders(ControlUiLinkReaderDescriptor[] readers) =>
        Volatile.Write(ref _advertisedControlUiLinkReaders, readers);

    private void ResetControlUiLinkReaders() =>
        Volatile.Write(ref _advertisedControlUiLinkReaders, []);
}
