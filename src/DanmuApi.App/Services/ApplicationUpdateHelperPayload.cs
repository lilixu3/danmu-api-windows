using System.Security.Cryptography;

namespace DanmuApi.App.Services;

internal static class ApplicationUpdateHelperPayload
{
    internal static readonly string[] NativeLibraries = ["libSkiaSharp.dll", "libHarfBuzzSharp.dll", "av_libglesv2.dll"];

    // The published GUI uses these external native files. Carry the current version beside its
    // copied EXE; loading them from the target directory would race with replacing that directory.
    internal static Task CopyAsync(string executable, string directory, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run(() => Copy(executable, directory, progress, cancellationToken), cancellationToken);

    internal static void Copy(string executable, string directory, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(executable)) ?? throw new IOException("原应用目录缺失");
        foreach (var name in NativeLibraries)
        {
            var path = Path.Combine(source, name);
            if (!File.Exists(path)) throw new IOException($"更新窗口运行依赖缺失：{name}");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("更新窗口依赖不能包含链接");
        }
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report("复制并校验更新助手");
        CopyAndVerify(executable, Path.Combine(directory, "DanmuApi.Updater.exe"));
        foreach (var name in NativeLibraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"复制并校验更新窗口依赖：{name}");
            CopyAndVerify(Path.Combine(source, name), Path.Combine(directory, name));
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void CopyAndVerify(string source, string destination)
    {
        File.Copy(source, destination, overwrite: false);
        using var original = File.OpenRead(source);
        using var copied = File.OpenRead(destination);
        if (original.Length != copied.Length || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(original), SHA256.HashData(copied)))
            throw new IOException("更新助手或运行依赖复制校验失败");
    }
}
