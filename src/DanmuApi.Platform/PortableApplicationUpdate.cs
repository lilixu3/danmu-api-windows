using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DanmuApi.Tests")]

namespace DanmuApi.Platform;

/// <summary>
/// 便携更新的文件进度。Phase 固定为 comparing、backing-up 或 replacing；
/// 比对总数包含所有非目录包条目，备份与替换总数仅包含变化文件。
/// 替换进度在既有事务日志批次提交后报告，不代表新版本已确认启动。
/// </summary>
public sealed record PortableUpdateProgress(string Phase, int Completed, int Total);

public static class PortableApplicationUpdate
{
    /// <summary>解包结果：<paramref name="Changed"/> 需要进入替换事务，<paramref name="Unchanged"/> 已与磁盘一致、不被触碰。</summary>
    public sealed record ExtractResult(IReadOnlyList<string> Changed, IReadOnlyList<string> Unchanged);

    public static IReadOnlyList<string> Extract(string archivePath, string stagingDirectory) =>
        ExtractChanged(archivePath, stagingDirectory, null).Changed;

    /// <summary>
    /// 解包更新包。<paramref name="targetDirectory"/> 非空时与已安装文件逐条比对（长度 + SHA256）：
    /// 内容已经相同的条目既不写入暂存目录，也不进入替换事务。判定依据是内容摘要，不是时间戳或版本号，
    /// 因此"跳过"只发生在磁盘上的字节确实等于更新包字节的时候——典型升级只有主程序变化，其余七千多个
    /// 文件因此完全不必备份、搬移或记账。
    /// 进度是同步的 Report 调用；初始、每个文件处理后及验证完成后各报告一次，Report 抛出的异常直接传播。
    /// </summary>
    public static ExtractResult ExtractChanged(string archivePath, string stagingDirectory, string? targetDirectory,
        IProgress<PortableUpdateProgress>? progress = null)
    {
        stagingDirectory = Root(stagingDirectory);
        var installed = targetDirectory is null ? null : Root(targetDirectory);
        if (Directory.Exists(stagingDirectory)) throw new IOException("更新暂存目录已存在");
        Directory.CreateDirectory(stagingDirectory);
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 30000) throw new IOException("更新包文件数量超出上限");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        var unchanged = new List<string>();
        // 比对阶段只读；同一目录前缀只验一次重解析点（写入阶段仍由 Replace 按文件复查）。
        var verifiedStages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verifiedInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalFiles = archive.Entries.Count(entry => !entry.FullName.EndsWith('/') && !entry.FullName.EndsWith('\\'));
        var completed = 0;
        progress?.Report(new("comparing", completed, totalFiles));
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var relative = ValidateRelativePath(entry.FullName);
            if (!names.Add(relative)) throw new IOException("更新包包含重复路径");
            if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new IOException("更新包不允许符号链接或重解析点");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            if (!IsManagedFile(relative)) throw new IOException($"更新包包含非应用文件：{relative}");
            total = checked(total + entry.Length);
            if (total > 2L * 1024 * 1024 * 1024) throw new IOException("更新解压大小超过2GiB限制");
            files.Add(relative);
            EnsureNoReparsePointsOnce(stagingDirectory, relative, verifiedStages);
            if (installed is not null && MatchesInstalledFile(installed, relative, entry, verifiedInstalled))
            {
                unchanged.Add(relative);
                completed++;
                progress?.Report(new("comparing", completed, totalFiles));
                continue;
            }
            var target = Path.Combine(stagingDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
            changed.Add(relative);
            completed++;
            progress?.Report(new("comparing", completed, totalFiles));
        }
        if (!files.Contains("DanmuApi.App.exe") ||
            !files.Contains(Path.Combine("runtime-bundle", "SHA256SUMS.txt")) ||
            !files.Contains(Path.Combine("git", "cmd", "git.exe")))
            throw new IOException("更新包缺少主程序、运行环境清单或随包 Git");
        progress?.Report(new("comparing", completed, totalFiles));
        return new(changed, unchanged);
    }

    /// <summary>已安装文件与包内条目长度和内容都相同才算命中；长度不同直接判为不同，避免为必然要写的文件多读一遍压缩流。</summary>
    private static bool MatchesInstalledFile(string installedDirectory, string relative, ZipArchiveEntry entry, HashSet<string> verified)
    {
        EnsureNoReparsePointsOnce(installedDirectory, relative, verified);
        var path = Path.Combine(installedDirectory, relative);
        var existing = new FileInfo(path);
        if (!existing.Exists || existing.Length != entry.Length) return false;
        using var packed = entry.Open();
        var packedHash = Convert.ToHexString(SHA256.HashData(packed));
        return string.Equals(packedHash, Hash(path), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsManagedFile(string relative) =>
        relative.Equals("DanmuApi.App.exe", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("av_libglesv2.dll", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("libHarfBuzzSharp.dll", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("libSkiaSharp.dll", StringComparison.OrdinalIgnoreCase) ||
        relative.StartsWith("runtime-bundle" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        relative.StartsWith("git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string ValidateRelativePath(string name)
    {
        var relative = name.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 4096 || relative.StartsWith('/') || relative.Contains(':') ||
            relative.Any(c => c < 32 || "<>\"|?*".Contains(c)) || relative.Split('/').Length > 64 ||
            relative.Split('/').Any(part => part is ".." or "." or "" || part.EndsWith(' ') || part.EndsWith('.') ||
                System.Text.RegularExpressions.Regex.IsMatch(part.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            throw new IOException("更新包路径非法");
        return relative.Replace('/', Path.DirectorySeparatorChar);
    }

    private const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxFiles = 30000;
    private sealed record Entry(string Path, bool Original, long Length, string? Hash, string State);
    private sealed record Journal(int Version, string Target, string Backup, string State, List<Entry> Files);
    public static string JournalPath(string backupDirectory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory)) + ".journal.json";

    /// <summary>
    /// 只替换传入的变化文件。备份与替换进度沿既有批次提交边界报告；最终替换进度在文件事务及兼容清单写完后报告。
    /// Report 抛出的异常同样触发自动恢复并显式报告失败，原始异常保留在 InnerException。
    /// </summary>
    public static void Replace(string targetDirectory, string stagingDirectory, string backupDirectory, IReadOnlyList<string> files,
        IProgress<PortableUpdateProgress>? progress = null) =>
        Replace(targetDirectory, stagingDirectory, backupDirectory, files, null, JournalBatchSize, progress);

    /// <summary>每文件提交一次事务日志时，整份日志（本仓库 7442 条时约 1.6 MB）要重写并落盘一次：
    /// 一次完整替换约 22000 次提交 ≈ 36 GB 写入。按批提交把同一件事压到几十 MB，而崩溃恢复的判据不变
    /// ——批内文件在被动到之前就已按整批标记为 Replacing，恢复只会多做无害的还原、不会漏还原。</summary>
    internal const int JournalBatchSize = 1024;

    // The observer lets tests snapshot each durable boundary without changing production recovery behavior.
    internal static void Replace(string targetDirectory, string stagingDirectory, string backupDirectory, IReadOnlyList<string> files, Action<string>? boundary) =>
        Replace(targetDirectory, stagingDirectory, backupDirectory, files, boundary, JournalBatchSize);

    internal static void Replace(string targetDirectory, string stagingDirectory, string backupDirectory, IReadOnlyList<string> files, Action<string>? boundary, int batchSize,
        IProgress<PortableUpdateProgress>? progress = null)
    {
        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "事务日志提交批次必须为正数");
        var target = Root(targetDirectory); var stage = Root(stagingDirectory); var backup = Root(backupDirectory);
        Separate(target, stage); Separate(target, backup); Separate(stage, backup);
        using var transactionLock = Lock(backup);
        if (Directory.Exists(backup) || File.Exists(JournalPath(backup))) throw new IOException("更新事务已存在，请先恢复或清理");
        if (files.Count is 0 or > MaxFiles) throw new IOException("更新文件数量超出上限");
        var entries = new List<Entry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0, originalTotal = 0, pathBytes = 0;
        foreach (var file in files)
        {
            var relative = ValidateRelativePath(file);
            if (!IsManagedFile(relative) || !names.Add(relative)) throw new IOException("更新文件清单包含非法或重复路径");
            pathBytes += relative.Length * 6L; // Worst-case JSON escaping, leaving room for metadata.
            if (pathBytes > 8 * 1024 * 1024) throw new IOException("更新文件路径总大小超出事务上限");
            EnsureNoReparsePoints(target, relative); EnsureNoReparsePoints(stage, relative);
            var source = new FileInfo(Path.Combine(stage, relative));
            if (!source.Exists) throw new FileNotFoundException("更新暂存文件缺失", source.FullName);
            total = checked(total + source.Length);
            var old = new FileInfo(Path.Combine(target, relative));
            originalTotal = checked(originalTotal + (old.Exists ? old.Length : 0));
            if (total > MaxBytes || originalTotal > MaxBytes) throw new IOException("更新文件大小超出上限");
            entries.Add(new Entry(relative, old.Exists, old.Exists ? old.Length : 0, old.Exists ? Hash(old.FullName) : null, "Pending"));
        }
        Directory.CreateDirectory(backup);
        var journal = new Journal(1, target, backup, "Preparing", entries);
        void Commit()
        {
            Save(journal);
            boundary?.Invoke("journal-saved");
        }
        Commit();
        try
        {
            boundary?.Invoke("journal-created");
            progress?.Report(new("backing-up", 0, entries.Count));
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Original)
                {
                    EnsureNoReparsePoints(target, entry.Path); EnsureNoReparsePoints(backup, entry.Path);
                    DurableCopy(Path.Combine(target, entry.Path), Path.Combine(backup, entry.Path));
                    VerifyBackup(backup, entry);
                }
                entries[i] = entry with { State = "BackedUp" };
                boundary?.Invoke("backed-up:" + entry.Path);
                if (IsBatchBoundary(i, entries.Count, batchSize))
                {
                    Commit();
                    progress?.Report(new("backing-up", i + 1, entries.Count));
                }
            }
            journal = journal with { State = "Replacing" }; Commit();
            progress?.Report(new("replacing", 0, entries.Count));
            for (var i = 0; i < entries.Count; i++)
            {
                // 整批先记成 Replacing 再动手：批内任何文件都可能已被替换，恢复必须把它们全部还原。
                if (i % batchSize == 0)
                {
                    for (var j = i; j < Math.Min(i + batchSize, entries.Count); j++)
                        if (entries[j].State == "BackedUp") entries[j] = entries[j] with { State = "Replacing" };
                    Commit();
                }
                var entry = entries[i];
                boundary?.Invoke("replace-intent:" + entry.Path);
                EnsureNoReparsePoints(target, entry.Path); EnsureNoReparsePoints(stage, entry.Path);
                var destination = Path.Combine(target, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(Path.Combine(stage, entry.Path), destination, true);
                boundary?.Invoke("file-replaced:" + entry.Path);
                entries[i] = entry with { State = "Installed" };
                boundary?.Invoke("installed:" + entry.Path);
                if (IsBatchBoundary(i, entries.Count, batchSize))
                {
                    Commit();
                    if (i + 1 < entries.Count) progress?.Report(new("replacing", i + 1, entries.Count));
                }
            }
            journal = journal with { State = "FilesCommitted" }; Commit();
            boundary?.Invoke("files-committed");
            // Retained for callers of the legacy Restore signature; recovery itself only trusts the journal.
            File.WriteAllLines(Path.Combine(backup, "replaced-files.txt"), entries.Select(e => e.Path));
            File.WriteAllLines(Path.Combine(backup, "original-files.txt"), entries.Where(e => e.Original).Select(e => e.Path));
            progress?.Report(new("replacing", entries.Count, entries.Count));
        }
        catch (Exception original)
        {
            try { RecoverCore(target, backup, null); }
            catch (Exception recovery) { throw new IOException($"应用替换失败且自动恢复失败；保留事务，请退出应用后执行恢复。替换错误：{original.GetType().Name}/0x{original.HResult:X8}；恢复错误：{recovery.GetType().Name}/0x{recovery.HResult:X8}", new AggregateException(original, recovery)); }
            throw new IOException($"应用替换失败，原版本已自动恢复；错误：{original.GetType().Name}/0x{original.HResult:X8}", original);
        }
    }

    private static bool IsBatchBoundary(int index, int count, int batchSize) =>
        (index + 1) % batchSize == 0 || index == count - 1;

    public static void Restore(string targetDirectory, string backupDirectory, IReadOnlyList<string> installed, IReadOnlyList<string> originals) =>
        Recover(targetDirectory, backupDirectory);

    public static string Recover(string targetDirectory, string backupDirectory) => Recover(targetDirectory, backupDirectory, null);

    internal static string Recover(string targetDirectory, string backupDirectory, Action<string>? boundary)
    {
        using var transactionLock = Lock(backupDirectory);
        return RecoverCore(targetDirectory, backupDirectory, boundary);
    }

    private static string RecoverCore(string targetDirectory, string backupDirectory, Action<string>? boundary)
    {
        var journal = Load(targetDirectory, backupDirectory);
        if (journal.State is "StartupConfirmed" or "Cleaned") return "新版本已确认启动，仅允许清理，不回滚";
        if (journal.State == "Restored") return "原版本已恢复";
        // Validate every needed backup before modifying any target file.
        foreach (var entry in journal.Files.Where(e => e.Original && e.State is "Replacing" or "Installed" or "Restoring"))
            VerifyBackup(journal.Backup, entry);
        journal = journal with { State = "Restoring" }; Save(journal);
        for (var i = journal.Files.Count - 1; i >= 0; i--)
        {
            var entry = journal.Files[i];
            if (entry.State is not ("Replacing" or "Installed" or "Restoring")) continue;
            journal.Files[i] = entry with { State = "Restoring" }; Save(journal);
            boundary?.Invoke("restore-intent:" + entry.Path);
            EnsureNoReparsePoints(journal.Target, entry.Path);
            var target = Path.Combine(journal.Target, entry.Path);
            if (entry.Original) DurableCopy(Path.Combine(journal.Backup, entry.Path), target, true);
            // 新增文件按批标记后可能还没被搬进来，父目录也可能还没建；此时"文件不存在"已是恢复目标。
            else if (File.Exists(target)) File.Delete(target);
            boundary?.Invoke("file-restored:" + entry.Path);
            journal.Files[i] = entry with { State = "Restored" }; Save(journal);
        }
        Save(journal with { State = "Restored" });
        return "原版本已恢复；可重新启动应用，恢复材料已保留";
    }

    /// <summary>Only a completely restored durable transaction may authorize reopening the original app.</summary>
    public static bool IsRestored(string targetDirectory, string backupDirectory)
    {
        using var transactionLock = Lock(backupDirectory);
        return Load(targetDirectory, backupDirectory).State == "Restored";
    }

    public static void MarkStartupConfirmed(string targetDirectory, string backupDirectory)
    {
        using var transactionLock = Lock(backupDirectory);
        var journal = Load(targetDirectory, backupDirectory);
        if (journal.State is "StartupConfirmed" or "Cleaned") return;
        if (journal.State != "FilesCommitted") throw new IOException("文件替换尚未提交，不能确认启动");
        Save(journal with { State = "StartupConfirmed" });
    }

    // Returns a warning rather than rolling back an application which already acknowledged startup.
    public static string? CleanupConfirmed(string targetDirectory, string backupDirectory, params string[] paths)
    {
        using var transactionLock = Lock(backupDirectory);
        var journal = Load(targetDirectory, backupDirectory);
        if (journal.State == "Cleaned") return null;
        if (journal.State != "StartupConfirmed") throw new IOException("尚未收到新版本启动确认，不能清理备份");
        try
        {
            var job = Path.GetDirectoryName(journal.Backup)!;
            foreach (var path in paths.Prepend(journal.Backup))
            {
                var full = Root(path);
                Separate(journal.Target, full);
                if (!full.Equals(journal.Backup, StringComparison.OrdinalIgnoreCase) &&
                    !(Path.GetFileName(full).Equals("stage", StringComparison.OrdinalIgnoreCase) && !File.Exists(full)) &&
                    !(Path.GetExtension(full).Equals(".zip", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full)))
                    throw new IOException("清理仅允许备份、暂存目录和ZIP更新包");
                if (!string.Equals(Path.GetDirectoryName(full), job, StringComparison.OrdinalIgnoreCase) ||
                    full.Equals(JournalPath(journal.Backup), StringComparison.OrdinalIgnoreCase)) throw new IOException("清理路径不属于更新任务");
                ValidateTree(full);
                if (Directory.Exists(full)) Directory.Delete(full, true);
                else File.Delete(full);
            }
            Save(journal with { State = "Cleaned" });
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Only type/HResult are recorded: filesystem exception text can contain user supplied values.
            var warning = $"cleanup-warning: 新版本已启动；清理未完成，可稍后重试 ({error.GetType().Name}, 0x{error.HResult:X8})";
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(journal.Backup)!, "cleanup-warning.txt"), warning);
            return warning;
        }
    }

    private static Journal Load(string targetDirectory, string backupDirectory)
    {
        var target = Root(targetDirectory); var backup = Root(backupDirectory); Separate(target, backup);
        var path = JournalPath(backup); EnsureNoReparsePoints(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new IOException("恢复事务超出大小上限");
        Journal journal;
        try { journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path)) ?? throw new IOException("恢复事务为空"); }
        catch (JsonException error) { throw new IOException("恢复事务格式错误", error); }
        if (journal.Version != 1 || !string.Equals(journal.Target, target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(journal.Backup, backup, StringComparison.OrdinalIgnoreCase) || journal.Files is null || journal.Files.Count is 0 or > MaxFiles ||
            journal.State is not ("Preparing" or "Replacing" or "FilesCommitted" or "Restoring" or "Restored" or "StartupConfirmed" or "Cleaned"))
            throw new IOException("恢复事务身份、状态或数量无效");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
        foreach (var entry in journal.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path)) throw new IOException("恢复文件项无效");
            var valid = ValidateRelativePath(entry.Path);
            if (!IsManagedFile(valid) || !names.Add(valid) || entry.Length < 0 || entry.Length > MaxBytes ||
                entry.State is not ("Pending" or "BackedUp" or "Replacing" or "Installed" or "Restoring" or "Restored") ||
                (entry.Original && (entry.Hash is null || entry.Hash.Length != 64 || !entry.Hash.All(Uri.IsHexDigit))))
                throw new IOException("恢复文件路径、状态或备份摘要无效");
            total = checked(total + entry.Length); if (total > MaxBytes) throw new IOException("恢复备份大小超出上限");
            EnsureNoReparsePoints(target, valid); EnsureNoReparsePoints(backup, valid);
        }
        return journal;
    }

    private static FileStream Lock(string backupDirectory)
    {
        var path = JournalPath(backupDirectory) + ".lock";
        EnsureNoReparsePoints(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void Save(Journal journal)
    {
        var path = JournalPath(journal.Backup); var temporary = path + ".tmp";
        EnsureNoReparsePoints(Path.GetDirectoryName(path)!, Path.GetFileName(path));
        EnsureNoReparsePoints(Path.GetDirectoryName(path)!, Path.GetFileName(temporary));
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, journal); stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void VerifyBackup(string backup, Entry entry)
    {
        EnsureNoReparsePoints(backup, entry.Path);
        var path = Path.Combine(backup, entry.Path);
        if (!File.Exists(path) || new FileInfo(path).Length != entry.Length || Hash(path) != entry.Hash)
            throw new IOException("恢复备份缺失或摘要不符；未删除恢复材料");
    }

    private static void DurableCopy(string source, string destination, bool overwrite = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output); output.Flush(true);
    }

    private static string Root(string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        EnsureNoReparsePoints(root, "");
        return root;
    }

    private static void Separate(string first, string second)
    {
        if (first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
            first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新目标、暂存和备份目录必须互不包含");
    }

    private static void ValidateTree(string path)
    {
        Root(path);
        if (!Directory.Exists(path)) return;
        var pending = new Stack<string>(); pending.Push(path); var count = 0;
        while (pending.Count > 0)
            foreach (var child in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                if (++count > MaxFiles * 2) throw new IOException("清理目录数量超出上限");
                Root(child);
                if (Directory.Exists(child)) pending.Push(child);
            }
    }

    /// <summary>
    /// 与 <see cref="EnsureNoReparsePoints"/> 同样的判据，但同一串目录前缀在一次调用里只查一次：
    /// 七千多个文件共享几十个目录，逐文件重走祖先与组件是纯重复开销。缓存只记录"已确认不是链接"的路径，
    /// 所以在首次触碰时存在的链接仍会显式失败；真正写入目标目录的文件由 <see cref="Replace"/> 再按文件复查。
    /// </summary>
    private static void EnsureNoReparsePointsOnce(string root, string relative, HashSet<string> verified)
    {
        var current = Path.GetFullPath(root);
        if (verified.Add(current))
            for (var ancestor = current; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                if ((File.Exists(ancestor) || Directory.Exists(ancestor)) && (File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("应用更新目录不能是链接");
        foreach (var component in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, component);
            if (!verified.Add(current)) continue;
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("应用更新路径包含链接");
        }
    }

    private static void EnsureNoReparsePoints(string root, string relative)
    {
        var current = Path.GetFullPath(root);
        for (var ancestor = current; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if ((File.Exists(ancestor) || Directory.Exists(ancestor)) && (File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("应用更新目录不能是链接");
        foreach (var component in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, component);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("应用更新路径包含链接");
        }
    }
}
