namespace DeskSphere.Core;

public static class IconLayoutCoordinates
{
    public const string MonitorPrefix = "monitor:";

    public static IconLayoutItem ToMonitorRelative(
        IconLayoutItem item, string device, int monitorLeft, int monitorTop, int viewLeft, int viewTop) =>
        item with
        {
            MonitorId = MonitorPrefix + device,
            PosX = item.PosX + viewLeft - monitorLeft,
            PosY = item.PosY + viewTop - monitorTop,
        };

    public static IconLayoutItem ToView(
        IconLayoutItem item, int monitorLeft, int monitorTop, int viewLeft, int viewTop, int currentDpi)
    {
        double scale = item.Dpi > 0 ? (double)currentDpi / item.Dpi : 1;
        int x = (int)Math.Round(item.PosX * scale);
        int y = (int)Math.Round(item.PosY * scale);
        return item with
        {
            Dpi = currentDpi,
            PosX = x + monitorLeft - viewLeft,
            PosY = y + monitorTop - viewTop,
        };
    }
}
