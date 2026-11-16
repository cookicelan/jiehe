using System.Security.Cryptography;
using System.Text.Json;

namespace Jiehe.Algocade.Infrastructure.Archives;

/// <summary>Called only AFTER Runtime terminal, release and process exit. Never touches a live TDMS.</summary>
public sealed class ArchiveOrganizer(string sourceRoot, string destinationRoot)
{
    public Task<string> OrganizeAsync(string committedPath, CancellationToken ct = default) => Task.Run(async () =>
    {
        var source = Path.GetFullPath(committedPath).TrimEnd(Path.DirectorySeparatorChar);
        var allowed = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!source.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(source)
            || !File.Exists(Path.Combine(source, "run.json")))
            throw new InvalidDataException("不是已知归档根内的完整 Run 目录，保留原文件不搬动。");
        Directory.CreateDirectory(destinationRoot);
        var target = Path.Combine(Path.GetFullPath(destinationRoot), Path.GetFileName(source) + "_" + Guid.NewGuid().ToString("N")[..8]);
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("目标目录不能位于源归档内部。");
        var files = new List<string>(); var directories = new Stack<string>(); directories.Push(source);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("归档内包含链接，保留源文件。");
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry); else files.Add(entry);
            }
        }
        // Persist relocation provenance before moving; contents and internal Runtime names stay intact.
        await File.WriteAllTextAsync(Path.Combine(source, "ui_location.json"), JsonSerializer.Serialize(new { original_path = source, organized_path = target, organized_at = DateTimeOffset.Now }), ct).ConfigureAwait(false);
        files.Add(Path.Combine(source, "ui_location.json"));
        if (Path.GetPathRoot(source)!.Equals(Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
        { Directory.Move(source, target); return target; }
        var stage = target + ".copying";
        Directory.CreateDirectory(stage);
        foreach (var file in files.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("归档内包含链接，保留源文件。");
            var relative = Path.GetRelativePath(source, file); var output = Path.Combine(stage, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using (var input = File.OpenRead(file)) using (var destination = new FileStream(output, FileMode.CreateNew))
                await input.CopyToAsync(destination, ct).ConfigureAwait(false);
            using var a = File.OpenRead(file); using var b = File.OpenRead(output);
            if (!SHA256.HashData(a).SequenceEqual(SHA256.HashData(b))) throw new IOException("归档复制校验失败，源文件保留。");
        }
        // Preserve Runtime internal filenames and manifests; external business aliases live in records.
        Directory.Move(stage, target);
        Directory.Delete(source, recursive: true); // Only verified committed files under the validated owned root.
        return target;
    }, ct);
}
