namespace AdofaiModManager.Views;

internal static class WindowLayout
{
    internal static double Scale(double width, double height)
    {
        if (width <= 0 || height <= 0) return 1;
        return Math.Min(1, Math.Min(width / 920, height / 620));
    }
}
