using SimpleBurn.Native;

namespace SimpleBurn.Services;

public static class ServiceFactory
{
    public static IDiscService Create()
    {
        if (PlatformHelper.IsMacOS) return new MacOsDiscService();
        if (PlatformHelper.IsLinux) return new LinuxDiscService();
        return new WindowsDiscService();
    }
}
