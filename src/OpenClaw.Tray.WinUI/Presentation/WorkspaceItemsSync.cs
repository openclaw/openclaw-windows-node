namespace OpenClawTray.Presentation;

internal static class WorkspaceItemsSync
{
    /// <summary>
    /// Places <paramref name="desired"/> at items[start..start+desired.Count) in order,
    /// moving only out-of-place objects so reused WinUI containers (and the selected
    /// NavigationViewItem) keep their identity. Callers remove stale items first.
    /// </summary>
    public static void Arrange(IList<object> items, int start, IReadOnlyList<object> desired, object? keepMounted = null)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var index = start + i;
            if (index < items.Count && ReferenceEquals(items[index], desired[i]))
                continue;
            // Removing a focused NavigationViewItem unloads its keyboard target. Move the
            // intervening siblings behind it instead; the resulting item order is identical.
            if (ReferenceEquals(desired[i], keepMounted) && items.IndexOf(desired[i]) is var previous && previous > index)
            {
                for (var j = index; j < previous; j++)
                {
                    var sibling = items[index];
                    items.RemoveAt(index);
                    items.Insert(previous, sibling);
                }
                continue;
            }
            items.Remove(desired[i]);
            items.Insert(index, desired[i]);
        }
    }
}
