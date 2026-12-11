namespace HD2Mimnt.Core.IO;

public static class PluginPackageLayout
{
    private static readonly string[] TargetFrameworks = ["net10.0", "net48"];

    public static string ResolveEntryPath(string rootDirectory, string entryFile, string? errorMessage = null)
    {
        var directPath = PathGuard.ResolveInsideRoot(rootDirectory,
            Path.Combine(rootDirectory, entryFile), errorMessage);
        if (File.Exists(directPath) || Path.GetFileName(entryFile) != entryFile)
        {
            return directPath;
        }

        foreach (var targetFramework in TargetFrameworks)
        {
            var candidate = PathGuard.ResolveInsideRoot(rootDirectory,
                Path.Combine(rootDirectory, targetFramework, entryFile), errorMessage);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return directPath;
    }
}
