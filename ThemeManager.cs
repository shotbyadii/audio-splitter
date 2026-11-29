using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace AudioSplitter;

internal static class ThemeManager
{
    public static void Apply(AppTheme theme)
    {
        var res = Application.Current.Resources;

        if (theme == AppTheme.ImaxAmber)
        {
            SetBrush(res, "ThemeBgBrush", "#040300");
            SetBrush(res, "ThemeCardBrush", "#060400");
            SetBrush(res, "ThemeSubCardBrush", "#0A0700");
            SetBrush(res, "ThemeControlBgBrush", "#080500");
            SetBrush(res, "ThemeMutedBrush", "#120C00");
            SetBrush(res, "ThemeBorderBrush", "#E5A00D");
            SetBrush(res, "ThemeFgBrush", "#FFBF24");
            SetBrush(res, "ThemeMutedFgBrush", "#D99B16");
            SetBrush(res, "ThemeSubtleFgBrush", "#B37C0B");
            SetBrush(res, "ThemeFrontAccentBrush", "#FFBF24");
            SetBrush(res, "ThemeFrontTextBrush", "#FFD147");
            SetBrush(res, "ThemeRearAccentBrush", "#F59E0B");
            SetBrush(res, "ThemeRearTextBrush", "#FFBF24");
            SetBrush(res, "ThemeSuccessBrush", "#FFBF24");
            SetBrush(res, "ThemeSuccessTextBrush", "#FFD147");
            SetBrush(res, "ThemeHeaderBarFgBrush", "#040300");

            // Authentic EL bottom-lit button gradient
            var btnGrad = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#050400"),
                (Color)ColorConverter.ConvertFromString("#241800"),
                new Point(0, 0),
                new Point(0, 1));
            res["ThemeButtonBgBrush"] = btnGrad;

            // Striped horizontal EL amber header bar
            res["ThemeHeaderBarBgBrush"] = CreateImaxBarBrush();

            res["ThemeCardRadius"] = new CornerRadius(1);
            res["ThemeSubCardRadius"] = new CornerRadius(0);
            res["ThemeControlRadius"] = new CornerRadius(0);
            res["ThemeCheckRadius"] = new CornerRadius(0);
            res["ThemeThumbRadius"] = new CornerRadius(0);
            res["ThemeThumbWidth"] = 10.0;
            res["ThemeThumbHeight"] = 16.0;

            res["ThemeUiFont"] = res["ImaxPixelFont"];
            res["ThemeDisplayFont"] = res["ImaxPixelFont"];
            res["ThemeTextRenderMode"] = TextRenderingMode.Aliased;
            res["ThemeGlowEffect"] = new DropShadowEffect
            {
                Color = (Color)ColorConverter.ConvertFromString("#FF9900"),
                BlurRadius = 7,
                ShadowDepth = 0,
                Opacity = 0.55
            };
        }
        else
        {
            SetBrush(res, "ThemeBgBrush", "#09090B");
            SetBrush(res, "ThemeCardBrush", "#0E0E12");
            SetBrush(res, "ThemeSubCardBrush", "#141418");
            SetBrush(res, "ThemeControlBgBrush", "#141418");
            SetBrush(res, "ThemeMutedBrush", "#18181B");
            SetBrush(res, "ThemeBorderBrush", "#27272A");
            SetBrush(res, "ThemeFgBrush", "#FAFAFA");
            SetBrush(res, "ThemeMutedFgBrush", "#A1A1AA");
            SetBrush(res, "ThemeSubtleFgBrush", "#71717A");
            SetBrush(res, "ThemeFrontAccentBrush", "#3B82F6");
            SetBrush(res, "ThemeFrontTextBrush", "#60A5FA");
            SetBrush(res, "ThemeRearAccentBrush", "#06B6D4");
            SetBrush(res, "ThemeRearTextBrush", "#22D3EE");
            SetBrush(res, "ThemeSuccessBrush", "#10B981");
            SetBrush(res, "ThemeSuccessTextBrush", "#34D399");
            SetBrush(res, "ThemeButtonBgBrush", "#18181B");
            SetBrush(res, "ThemeHeaderBarBgBrush", "#141418");
            SetBrush(res, "ThemeHeaderBarFgBrush", "#A1A1AA");

            res["ThemeCardRadius"] = new CornerRadius(16);
            res["ThemeSubCardRadius"] = new CornerRadius(12);
            res["ThemeControlRadius"] = new CornerRadius(10);
            res["ThemeCheckRadius"] = new CornerRadius(3);
            res["ThemeThumbRadius"] = new CornerRadius(99);
            res["ThemeThumbWidth"] = 13.0;
            res["ThemeThumbHeight"] = 13.0;

            res["ThemeUiFont"] = res["SlateSans"];
            res["ThemeDisplayFont"] = res["SlateMono"];
            res["ThemeTextRenderMode"] = TextRenderingMode.Auto;
            res["ThemeGlowEffect"] = null;
        }
    }

    private static DrawingBrush CreateImaxBarBrush()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E8A317")),
            null,
            new RectangleGeometry(new Rect(0, 0, 4, 3))));
        group.Children.Add(new GeometryDrawing(
            new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CC880A")),
            null,
            new RectangleGeometry(new Rect(0, 2, 4, 1))));

        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 4, 3),
            ViewportUnits = BrushMappingMode.Absolute
        };
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        res[key] = new SolidColorBrush(color);
    }
}
