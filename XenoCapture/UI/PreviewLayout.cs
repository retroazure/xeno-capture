using System.Windows;
using System.Windows.Controls;

namespace XenoCapture.UI;

// Keep the native video child attached to the same parent throughout playback.
// In windowed mode the preview card provides the slot. Fullscreen uses the client area.
internal sealed class PreviewLayout : Panel
{
    internal FrameworkElement? PreviewSlot { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren) child.Measure(availableSize);
        return InternalChildren[0].DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var client = new Rect(finalSize);
        var controls = InternalChildren[0];
        controls.Arrange(client);
        var video = controls.Visibility == Visibility.Collapsed || PreviewSlot == null
            ? client
            : new Rect(PreviewSlot.TranslatePoint(new Point(), this), PreviewSlot.RenderSize);
        InternalChildren[1].Arrange(video);
        return finalSize;
    }
}
