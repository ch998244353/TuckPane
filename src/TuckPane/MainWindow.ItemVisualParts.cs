using Microsoft.UI.Xaml.Controls;
using TuckPane.Controls;

namespace TuckPane;

public sealed partial class MainWindow
{
    private sealed record ItemParts(
        Grid IconContainer, StackPanel Content, FontIcon Fallback, Image Image,
        OrganizerPreviewControl Preview, TextBlock Name);

    private readonly Dictionary<Border, ItemParts> _itemParts = [];

    private ItemParts? ResolveItemParts(Border host)
    {
        if (_itemParts.TryGetValue(host, out ItemParts? parts)) return parts;
        if (FindItemPart<Grid>(host, "ItemIconContainer") is not Grid icon ||
            FindItemPart<StackPanel>(host, "ItemContent") is not StackPanel content ||
            FindItemPart<FontIcon>(host, "ItemFallbackIcon") is not FontIcon fallback ||
            FindItemPart<Image>(host, "ItemImage") is not Image image ||
            FindItemPart<OrganizerPreviewControl>(host, "OrganizerPreview") is not OrganizerPreviewControl preview ||
            FindItemPart<TextBlock>(host, "ItemNameText") is not TextBlock name) return null;

        parts = new(icon, content, fallback, image, preview, name);
        _itemParts.Add(host, parts);
        return parts;
    }
}
