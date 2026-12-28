// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace Winawdl.Xiatiao;

public sealed class GalleryShortName : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string name) return "";
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.Length == 0 ? name : stem;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

// Letterbox every image in its slot. The Live Photo action and held preview
// share the actual image bounds, even for portrait shots in a wide slot.
public sealed class GalleryArtwork : Decorator
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(GalleryArtwork), new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(GalleryArtwork), new FrameworkPropertyMetadata("",
            FrameworkPropertyMetadataOptions.AffectsRender));
    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public string Kind { get => (string?)GetValue(KindProperty) ?? ""; set => SetValue(KindProperty, value); }

    private static readonly Brush PaperInk = Frozen(0xff, 0x62);
    private static readonly Brush Fold = Frozen(0xff, 0xdc);
    private static readonly Brush Shadow = Frozen(0x18, 0);
    private static readonly Pen Edge = new(Frozen(0x32, 0), 0.8);
    private static readonly Brush Badge = Frozen(0xaa, 0x18);
    private static readonly Geometry Play = Geometry.Parse("M0,0 L5,3.5 0,7 Z");
    private Rect _bounds;

    private static Brush Frozen(byte alpha, byte value)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, value, value, value));
        brush.Freeze();
        return brush;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double aspect = Source is { Width: > 0, Height: > 0 } image ? image.Width / image.Height : 0.76;
        double width = Math.Min(finalSize.Width, finalSize.Height * aspect);
        double height = Math.Min(finalSize.Height, finalSize.Width / aspect);
        _bounds = new Rect((finalSize.Width - width) / 2, (finalSize.Height - height) / 2, width, height);
        Child?.Arrange(_bounds);
        return finalSize;
    }

    protected override void OnRender(DrawingContext context)
    {
        var box = _bounds;
        if (box.Width < 1 || box.Height < 1) return;
        double radius = RenderSize.Height switch { > 100 => 4, > 60 => 3, _ => 2 };
        if (Source is { } image)
        {
            // A local shadow is cheaper than a bitmap effect on every recycled cell.
            if (box.Height > 20) context.DrawRoundedRectangle(Shadow, null,
                new Rect(box.X - 0.5, box.Y + 1, box.Width + 1, box.Height + 1), radius, radius);
            context.DrawRoundedRectangle(new ImageBrush(image), Edge, box, radius, radius);
        }
        else DrawDocument(context, box);
        if (RenderSize.Height > 20 && Kind is "MOV" or "MP4" or "M4V" or "AVI" or "MKV" or "WEBM")
            DrawVideoBadge(context, box);
    }

    private FormattedText Label(string text, double size, Brush brush) => new(
        text, L.Culture, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal),
        size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void DrawDocument(DrawingContext context, Rect box)
    {
        double fold = box.Width * 0.28;
        double corner = Math.Min(4, box.Width / 8);
        var sheet = new StreamGeometry();
        using (var path = sheet.Open())
        {
            path.BeginFigure(new Point(box.Left + corner, box.Top), true, true);
            path.LineTo(new Point(box.Right - fold, box.Top), true, false);
            path.LineTo(new Point(box.Right, box.Top + fold), true, false);
            path.LineTo(new Point(box.Right, box.Bottom - corner), true, false);
            path.QuadraticBezierTo(box.BottomRight, new Point(box.Right - corner, box.Bottom), true, false);
            path.LineTo(new Point(box.Left + corner, box.Bottom), true, false);
            path.QuadraticBezierTo(box.BottomLeft, new Point(box.Left, box.Bottom - corner), true, false);
            path.LineTo(new Point(box.Left, box.Top + corner), true, false);
            path.QuadraticBezierTo(box.TopLeft, new Point(box.Left + corner, box.Top), true, false);
        }
        context.DrawGeometry(Brushes.White, Edge, sheet);
        var flap = new StreamGeometry();
        using (var path = flap.Open())
        {
            path.BeginFigure(new Point(box.Right - fold, box.Top), true, true);
            path.LineTo(new Point(box.Right - fold, box.Top + fold), false, false);
            path.LineTo(new Point(box.Right, box.Top + fold), false, false);
        }
        context.DrawGeometry(Fold, null, flap);
        if (box.Height < 20 || box.Width < 12) return;
        var caption = Label(Kind is "URL" or "WEBLOC" ? L.T("网页") : Kind,
            box.Height switch { > 100 => 13, > 60 => 11, _ => 9 }, PaperInk);
        caption.MaxTextWidth = box.Width - 6;
        caption.MaxLineCount = 1;
        caption.Trimming = TextTrimming.CharacterEllipsis;
        caption.TextAlignment = TextAlignment.Center;
        context.DrawText(caption, new Point(box.Left + 3, box.Top + box.Height * 0.77 - caption.Height / 2));
    }

    private void DrawVideoBadge(DrawingContext context, Rect box)
    {
        if (box.Width < 19 || box.Height < 19) return;
        var time = Source == null || RenderSize.Height < 60 ? "" : GalleryVideo.GetDuration(Source);
        var label = time.Length > 0 ? Label(time, 11, Brushes.White) : null;
        if (label != null && label.Width + 22 > box.Width) label = null;
        double width = label == null ? 16 : label.Width + 17;
        var badge = new Rect(box.Right - width - 3, box.Bottom - 19, width, 16);
        context.DrawRoundedRectangle(Badge, null, badge, 8, 8);
        if (label != null) context.DrawText(label, new Point(badge.Left + 12, badge.Top + (16 - label.Height) / 2));
        context.PushTransform(new TranslateTransform(badge.Left + (label == null ? 6 : 4), badge.Top + 4.5));
        context.DrawGeometry(Brushes.White, null, Play);
        context.Pop();
    }
}
