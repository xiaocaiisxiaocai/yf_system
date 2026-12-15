using Yf.Api.Modules.Files;

namespace Yf.Api.Tests;

public sealed class FilesStorageSafetyTests
{
    [Theory]
    [InlineData("drawing.PDF", "pdf")]
    [InlineData("archive.tar.gz", "gz")]
    [InlineData("pdf", "")]
    [InlineData("README", "")]
    [InlineData("trailing.", "")]
    public void ExtensionComesOnlyFromTheLastDotSuffix(string name, string expected)
    {
        Assert.Equal(expected, UploadService.ExtensionOf(name));
    }

    [Theory]
    [InlineData("normal-report.pdf", false)]
    [InlineData("invoice\u202efdp.exe", true)]
    [InlineData("folder/file.pdf", true)]
    [InlineData("line\nfeed.pdf", true)]
    public void UnsafeFileNameCharactersIncludeUnicodeFormattingControls(string name, bool expected)
    {
        Assert.Equal(expected, UploadService.HasUnsafeFileNameCharacter(name));
    }

    [Fact]
    public void CleanupFailureDiagnosticsDoNotExposeExceptionMessagesOrPaths()
    {
        var code = UploadService.SafeFailureCode(new IOException(@"failed D:\private\token\chunk.bin"));

        Assert.Contains(nameof(IOException), code, StringComparison.Ordinal);
        Assert.DoesNotContain("private", code, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", code, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecursiveDeleteIsIdempotentAndRejectsTempLinkEscapingStorageRoot()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "yf_file_delete_" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(sandbox, "storage");
        var outside = Path.Combine(sandbox, "outside");
        var tempLink = Path.Combine(root, "tmp");
        var sessionId = Guid.NewGuid().ToString("D");
        var outsideSession = Path.Combine(outside, sessionId);
        var outsidePayload = Path.Combine(outsideSession, "keep.part");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outsideSession);
        await File.WriteAllTextAsync(outsidePayload, "must survive", TestContext.Current.CancellationToken);

        try
        {
            var candidate = FileStorage.SessionDirectory(FileStorage.Root(root), sessionId);
            Assert.False(FileStorage.DeleteDirectoryTree(
                root, candidate, CancellationToken.None));

            Directory.CreateSymbolicLink(tempLink, outside);

            Assert.Throws<InvalidOperationException>(() =>
                FileStorage.DeleteDirectoryTree(root, candidate, CancellationToken.None));

            Assert.True(File.Exists(outsidePayload));
            Assert.Equal("must survive", await File.ReadAllTextAsync(outsidePayload, TestContext.Current.CancellationToken));
        }
        finally
        {
            // Remove the link itself without recursive deletion, then clean the owned sandbox.
            if (Directory.Exists(tempLink)
                && (new DirectoryInfo(tempLink).Attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(tempLink, recursive: false);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: false);
        }
    }

    [Fact]
    public void RecursiveDeleteRejectsAnAliasToAnotherTreeInsideTheSameRoot()
    {
        var root = Directory.CreateTempSubdirectory("yf_delete_alias_").FullName;
        var real = Directory.CreateDirectory(Path.Combine(root, "kept")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(real, "child")).FullName;
        var payload = Path.Combine(child, "keep.part");
        var link = Path.Combine(root, "disposable");
        try
        {
            File.WriteAllText(payload, "keep");
            Directory.CreateSymbolicLink(link, real);
            var ct = TestContext.Current.CancellationToken;
            Assert.Throws<InvalidOperationException>(() => FileStorage.DeleteDirectoryTree(root, link, ct));
            Assert.Throws<InvalidOperationException>(() => FileStorage.DeleteDirectoryTree(root, Path.Combine(link, "child"), ct));
            Assert.Equal("keep", File.ReadAllText(payload));
            Directory.Delete(link, recursive: false);
            Assert.True(FileStorage.DeleteDirectoryTree(root, real, ct));
            Assert.False(FileStorage.DeleteDirectoryTree(root, real, ct));
        }
        finally
        {
            if (new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link, recursive: false);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DirectoryCreationRejectsEscapingLinkBeforeCreatingOutsideStorageRoot()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "yf_file_create_" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(sandbox, "storage");
        var outside = Path.Combine(sandbox, "outside");
        var tempLink = Path.Combine(root, "tmp");
        var sessionId = Guid.NewGuid().ToString("D");
        var outsideSession = Path.Combine(outside, sessionId);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);

        try
        {
            Directory.CreateSymbolicLink(tempLink, outside);

            Assert.Throws<InvalidOperationException>(() => FileStorage.CreateDirectoryWithin(
                root, FileStorage.SessionDirectory(FileStorage.Root(root), sessionId), CancellationToken.None));

            Assert.False(Directory.Exists(outsideSession));
        }
        finally
        {
            if (Directory.Exists(tempLink)
                && (new DirectoryInfo(tempLink).Attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(tempLink, recursive: false);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: false);
        }
    }
}
