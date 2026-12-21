using AdofaiModManager.Models;

namespace AdofaiModManager.Views;

internal enum InstalledState { All, Enabled, Disabled, Updatable }

internal static class InstalledModFilter
{
    internal static bool Matches(InstalledMod mod, string query, InstalledState state)
    {
        var matchesState = state switch
        {
            InstalledState.Enabled => mod.IsEnabled,
            InstalledState.Disabled => !mod.IsEnabled,
            InstalledState.Updatable => mod.HasUpdate,
            _ => true
        };
        return matchesState && (query.Length == 0 || mod.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || mod.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
            || mod.Author?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }
}
