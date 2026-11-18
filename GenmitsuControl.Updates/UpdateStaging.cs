using System.Text.Json;

namespace GenmitsuControl.Updates;

public static class UpdateStaging
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MillBeam", "Updates");
    private static readonly string[] OwnedFiles = ["MillBeam.download", "install-plan.json", "InstallUpdate.ps1",
        "ready", "ready.tmp", "cancel", "result.json", "result.json.tmp", "RolledBack.seen", "NotInstalled.seen", "RecoveryRequired.seen"];

    public static IReadOnlyList<string> CollectStartupMessages(string targetPath) => Collect(Root, targetPath, DateTime.UtcNow);

    internal static IReadOnlyList<string> Collect(string root, string targetPath, DateTime now)
    {
        var messages = new List<string>();
        var cutoff = now.AddDays(-1);
        try
        {
            var parent = new DirectoryInfo(root);
            if (!parent.Exists) return messages;
            for (var ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
                if (ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint)) return messages;
            foreach (var directory in parent.EnumerateDirectories())
            {
                if (!Guid.TryParseExact(directory.Name, "N", out _) || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try
                {
                    var files = directory.GetFileSystemInfos();
                    if (files.Any(file => file is DirectoryInfo || file.Attributes.HasFlag(FileAttributes.ReparsePoint))) continue;
                    if (ReadNewMessage(directory.FullName, targetPath) is { } message) messages.Add(message);
                    if (directory.LastWriteTimeUtc >= cutoff ||
                        files.Any(file => file.LastWriteTimeUtc >= cutoff || !OwnedFiles.Contains(file.Name))) continue;
                    foreach (var name in OwnedFiles) File.Delete(Path.Combine(directory.FullName, name));
                    directory.Delete(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return messages;
    }

    private static string? ReadNewMessage(string directory, string targetPath)
    {
        try
        {
            var result = Path.Combine(directory, "result.json");
            if (!File.Exists(result)) return null;
            using var report = JsonDocument.Parse(File.ReadAllBytes(result));
            var record = report.RootElement;
            string? status = record.GetProperty("Status").GetString();
            if (status is not ("RolledBack" or "NotInstalled" or "RecoveryRequired")) return null;
            var seen = Path.Combine(directory, status + ".seen");
            if (File.Exists(seen) || record.GetProperty("Message").GetString() is not { Length: > 0 } detail) return null;
            string? target;
            if (record.TryGetProperty("TargetPath", out var field)) target = field.GetString();
            else
            {
                // Earlier helpers recorded the install path only in their plan.
                using var plan = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "install-plan.json")));
                target = plan.RootElement.GetProperty("TargetPath").GetString();
            }
            if (!string.Equals(target, targetPath, StringComparison.OrdinalIgnoreCase)) return null;
            // Leave the report available to installers that may still be polling.
            using var marker = new FileStream(seen, FileMode.CreateNew, FileAccess.Write);
            return detail;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // A partial legacy result or a notification claimed by another instance
            // must not prevent age-based cleanup of this directory.
            return null;
        }
    }
}
