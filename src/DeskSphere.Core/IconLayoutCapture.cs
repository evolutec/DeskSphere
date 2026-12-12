namespace DeskSphere.Core;

public static class IconLayoutCapture
{
    public static bool ContainsExpectedSavedItems(
        IEnumerable<IconLayoutItem> snapshot,
        IEnumerable<IconLayoutItem> saved,
        IReadOnlySet<string> expected)
    {
        var names = snapshot.Select(i => i.ItemName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return saved.All(i => !expected.Contains(i.ItemName) || names.Contains(i.ItemName));
    }
}
