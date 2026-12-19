using Yf.Api.Modules.Files;

namespace Yf.Api.Tests;

/// <summary>
/// The orphan blob/image scans resume from an in-memory path cursor every cycle. Resuming must skip the
/// subtrees before the cursor without changing which files come next or in what order.
/// </summary>
public sealed class OrphanScanOrderTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "yf-orphan-scan-" + Guid.NewGuid().ToString("N"));

    public OrphanScanOrderTests()
    {
        // Names chosen so a directory, a longer sibling file and a punctuated sibling share a prefix.
        foreach (var relative in new[]
                 {
                     "a/x", "a/y", "a.txt", "a-b/z", "ab/cd/1111", "ab/cd/2222", "ab/ce/3333", "ab/c", "b",
                 })
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
        }
        Directory.CreateDirectory(Path.Combine(root, "ab", "empty"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static string Key(string path) => path.Replace(Path.DirectorySeparatorChar, '\u0001');

    [Fact]
    public void ResumingAfterAnyFileYieldsExactlyTheRemainingFilesInOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = FilesMaintenanceService.EnumerateRegularFiles(root, null, ct).ToArray();
        Assert.Equal(9, full.Length);
        Assert.Equal(full.OrderBy(Key, StringComparer.Ordinal), full);

        for (var index = 0; index < full.Length; index++)
            Assert.Equal(full[(index + 1)..], FilesMaintenanceService.EnumerateRegularFiles(root, full[index], ct));
    }

    [Fact]
    public void ResumingAfterADeletedCursorContinuesWithTheNextFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = FilesMaintenanceService.EnumerateRegularFiles(root, null, ct).ToArray();
        var cursor = Path.Combine(root, "ab", "cd", "1111");
        File.Delete(cursor);
        var expected = full.Where(path => path != cursor && string.CompareOrdinal(Key(path), Key(cursor)) > 0);
        Assert.Equal(expected, FilesMaintenanceService.EnumerateRegularFiles(root, cursor, ct));

        // A cursor whose whole directory is gone resumes with the first entry sorting after it.
        Directory.Delete(Path.Combine(root, "ab", "cd"), recursive: true);
        Assert.Equal(full.Where(path => string.CompareOrdinal(Key(path), Key(cursor)) > 0 && File.Exists(path)),
            FilesMaintenanceService.EnumerateRegularFiles(root, cursor, ct));
    }

    [Fact]
    public void ACursorPastTheLastFileYieldsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Empty(FilesMaintenanceService.EnumerateRegularFiles(root, Path.Combine(root, "zzz"), ct));
    }
}
