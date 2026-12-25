namespace PX86.Grpc;

internal static partial class Cdp
{
    // Every handler area. A method registered here is served by CdpRouter; any other
    // method of the protocol answers Unimplemented.
    static partial void RegisterHandlers()
    {
        RegisterTarget();
        RegisterSession();
        RegisterDebug();
        RegisterGames();
        RegisterDevices();
        RegisterSettings();
        RegisterMedia();
        RegisterEmulator();
        RegisterTrace();
        RegisterSoftware();
        RegisterCheats();
        RegisterStorage();
        RegisterSearch();
        RegisterSnapshots();
        RegisterWatch();
        RegisterCode();
    }
}
