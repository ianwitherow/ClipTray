using System.Windows;
using System.Windows.Media;

namespace ClipTray.Services;

public static class Theme
{
    public static readonly string[] AccentChoices =
    { "#7C6CF6", "#4C9AFF", "#2FBF9B", "#E8A33D", "#F2687A", "#C46BF2" };

    public static void ApplyAccent(string hex)
    {
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(hex)!; }
        catch { c = (Color)ColorConverter.ConvertFromString(AccentChoices[0])!; }

        var res = Application.Current.Resources;
        res["Accent"] = new SolidColorBrush(c);
        res["AccentSoft"] = new SolidColorBrush(Color.FromArgb(0x3D, c.R, c.G, c.B));
        res["AccentFaint"] = new SolidColorBrush(Color.FromArgb(0x1F, c.R, c.G, c.B));
    }
}
