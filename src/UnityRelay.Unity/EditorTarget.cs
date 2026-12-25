using UnityRelay.Core.Models;

namespace UnityRelay.Unity;

public static class EditorTarget
{
    public static EditorInstance Resolve(IEnumerable<EditorInstance> editors, string target)
    {
        if (Path.IsPathFullyQualified(target))
        {
            var directory = new DirectoryInfo(target);
            while (directory != null)
            {
                var root = Path.TrimEndingDirectorySeparator(directory.FullName);
                var match = editors.SingleOrDefault(e => string.Equals(root,
                    Path.TrimEndingDirectorySeparator(e.ProjectPath), StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
                // Never route a closed nested Unity project into its parent.
                if (File.Exists(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"))) break;
                directory = directory.Parent;
            }
        }
        else
        {
            var matches = editors.Where(e => e.ProcessId.ToString() == target ||
                string.Equals(e.ProjectName, target, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1)
                throw new InvalidOperationException("Ambiguous target. Use the full project path or PID.");
        }
        throw new InvalidOperationException("No matching Unity Editor. Run list to find an open project.");
    }
}
