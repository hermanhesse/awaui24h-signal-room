using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using SignalRoom.Desktop;

LaunchOptions.Demo = args.Contains("--demo");
return AwAppBuilder.Create()
#if DEBUG
    .UseDevToolsPanel()
#endif
    .Run<MainPage>(args, window =>
    {
        window.Title = "近场 · SIGNAL ROOM";
        window.Size = new Size(1280, 830);
    });

namespace SignalRoom.Desktop
{
    internal static class LaunchOptions
    {
        public static bool Demo { get; set; }
    }
}
