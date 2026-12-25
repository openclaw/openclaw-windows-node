using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;

namespace OpenClaw.SetupEngine.Tests;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class LocalAiInstallRecoveryTests
{
    [Fact]
    public async Task ModelInstall_ResumesExactPartialWithValidatedRange()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, modelBytes[..4]);
        RangeHeaderValue? observedRange = null;
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            observedRange = request.Headers.Range;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(modelBytes[4..]),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                4,
                modelBytes.Length - 1,
                modelBytes.Length);
            return response;
        }));

        var result = await CreateModelInstaller(client, temp.Path).InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);

        Assert.Equal("bytes=4-", observedRange?.ToString());
        Assert.Equal(modelPath, result.ModelPath);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
        Assert.False(File.Exists(partialPath));
    }

    [Fact]
    public async Task ModelInstall_ServerIgnoringRangeRestartsFromZero()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, "old"u8.ToArray());
        using var client = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(modelBytes),
        }));

        await CreateModelInstaller(client, temp.Path).InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
    }

    [Fact]
    public async Task ModelInstall_WrongLengthFullResponsePreservesPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        using var client = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2 }),
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_LockedPartialReleasesCacheDirectory()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        string destinationDirectory = Path.GetDirectoryName(partialPath)!;
        Directory.CreateDirectory(destinationDirectory);
        await File.WriteAllBytesAsync(partialPath, modelBytes[..4]);
        using (new FileStream(partialPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var client = new HttpClient(new DelegateHandler(_ =>
                throw new InvalidOperationException("A locked partial must fail before the download.")));

            await Assert.ThrowsAsync<IOException>(() =>
                CreateModelInstaller(client, temp.Path).InstallAsync(
                    temp.Path,
                    component,
                    model,
                    progress: null,
                    CancellationToken.None));
        }

        const FileOptions backupSemantics = (FileOptions)0x02000000; // FILE_FLAG_BACKUP_SEMANTICS
        using var destination = File.OpenHandle(
            destinationDirectory,
            FileMode.Open,
            FileAccess.Read,
            FileShare.None,
            backupSemantics);
        using var cacheRoot = File.OpenHandle(
            CacheRoot(temp.Path),
            FileMode.Open,
            FileAccess.Read,
            FileShare.None,
            backupSemantics);
        Assert.False(destination.IsInvalid);
        Assert.False(cacheRoot.IsInvalid);
    }

    [Fact]
    public async Task ModelInstall_FullResponseWithoutLengthPreservesPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(new byte[] { 1, 2 });
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_InterruptedStageIsReclaimedForTheSameArtifact()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        string stagePath = Path.Combine(
            Path.GetDirectoryName(partialPath)!,
            HuggingFaceModelInstaller.IncomingStageName(model.Weights));
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        await File.WriteAllBytesAsync(stagePath, new byte[] { 9, 9, 9, 9, 9 });
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(new byte[] { 1, 2 });
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
        Assert.False(File.Exists(stagePath));
    }

    [Fact]
    public async Task ModelInstall_RangeResumeRemovesInterruptedStage()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        string stagePath = Path.Combine(
            Path.GetDirectoryName(partialPath)!,
            HuggingFaceModelInstaller.IncomingStageName(model.Weights));
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        await File.WriteAllBytesAsync(stagePath, new byte[1024]);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(modelBytes[4..]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(4, modelBytes.Length - 1, modelBytes.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
        Assert.False(File.Exists(stagePath));
    }

    [Fact]
    public async Task ModelInstall_RangeResumeSucceedsWhenLeftoverStageCannotBeRemoved()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, modelBytes[..4]);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(modelBytes[4..]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(4, modelBytes.Length - 1, modelBytes.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyFailAbandonedCleanup = () =>
            throw new IOException("The leftover incoming file is open without sharing.");

        HuggingFaceModelInstallResult result = await installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelInstall_FreshPublicationRejectionDeletesTheNewFile(bool inspectionFailed)
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, _) = ResolveModelPaths(temp.Path, component, model);
        using var client = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(modelBytes) }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        Exception rejection = inspectionFailed
            ? new IOException("The published directory could not be inspected.")
            : new InvalidDataException("The published directory changed.");
        installer.TestOnlyBeforePublicationCheck = () => throw rejection;

        Exception? failure = await Record.ExceptionAsync(() => installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None));

        Assert.Same(rejection, failure);
        Assert.False(File.Exists(modelPath));
    }

    [Fact]
    public async Task ModelInstall_RejectedStageClaimKeepsPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(modelBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyStageClaimFailure = () =>
            new InvalidDataException("The incoming model file is a reparse point.");

        await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_FullResponseWithoutLengthAcceptsMatchingBody()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, "old"u8.ToArray());
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(modelBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
        Assert.False(File.Exists(partialPath));
    }

    [Fact]
    public async Task ModelInstall_RealHttpsLengthlessResponsePreservesPartialAndStagesInCache()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        string work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(work);
        string previousDirectory = Environment.CurrentDirectory;
        Environment.CurrentDirectory = work;
        try
        {
            await using var endpoint = await LengthlessHttpsEndpoint.StartAsync(new byte[] { 1, 2 });
            using HttpClient client = endpoint.CreateClient();

            await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
                CreateModelInstaller(client, temp.Path).InstallAsync(
                    temp.Path,
                    component,
                    model,
                    progress: null,
                    CancellationToken.None));

            Assert.Contains("Range: bytes=4-", endpoint.RequestText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length:", endpoint.ResponseHead, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
            Assert.Empty(Directory.GetFileSystemEntries(work));
            Assert.DoesNotContain(
                Directory.GetFiles(Path.GetDirectoryName(partialPath)!),
                path => Path.GetFileName(path).StartsWith("openclaw-incoming-", StringComparison.Ordinal));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
        }
    }

    [Fact]
    public async Task ModelInstall_RealHttpsLengthlessMatchingBodyInstallsFromCache()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, modelBytes[..4]);
        string work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(work);
        string previousDirectory = Environment.CurrentDirectory;
        Environment.CurrentDirectory = work;
        try
        {
            await using var endpoint = await LengthlessHttpsEndpoint.StartAsync(modelBytes);
            using HttpClient client = endpoint.CreateClient();

            HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
                .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

            Assert.Contains("Range: bytes=4-", endpoint.RequestText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Content-Length:", endpoint.ResponseHead, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
            Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
            Assert.False(File.Exists(partialPath));
            Assert.Empty(Directory.GetFileSystemEntries(work));
        }
        finally
        {
            Environment.CurrentDirectory = previousDirectory;
        }
    }

    [Fact]
    public async Task ModelInstall_FailedPublicationKeepsPartialAndRemovesStage()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(modelBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyBeforePublicationCheck = () =>
            throw new InvalidDataException("The Hugging Face cache migration destination directory changed during promotion.");

        await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
        Assert.False(File.Exists(modelPath));
        await using FileStream reopened = new(partialPath, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(kept.Length, reopened.Length);
        Assert.DoesNotContain(
            Directory.GetFiles(Path.GetDirectoryName(partialPath)!),
            path => Path.GetFileName(path).StartsWith("openclaw-incoming-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelInstall_FullCacheStopsOnceAndKeepsPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            var content = new ByteArrayContent(modelBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyStageClaimFailure = () => new IOException(
            "The Hugging Face cache migration temporary file could not be claimed safely. " +
            "There is not enough space on the disk. (Win32 error 112).");

        HuggingFaceModelInstallException error = await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            installer.InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None));

        Assert.Equal(1, requests);
        Assert.True(error.IsCacheFull);
        Assert.Contains("Free disk space", error.Message, StringComparison.Ordinal);
        Assert.Contains("retry the download", error.Message, StringComparison.Ordinal);
        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_FullCacheDuringStageWriteStopsOnceAndRemovesStage()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            var content = new ByteArrayContent(modelBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyFailBufferedStageWrite = stream =>
        {
            stream.Write(new byte[8192]);
            throw new IOException("There is not enough space on the disk. (Win32 error 112).");
        };

        HuggingFaceModelInstallException error = await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            installer.InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None));

        Assert.Equal(1, requests);
        Assert.Contains("retry the download", error.Message, StringComparison.Ordinal);
        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.GetDirectoryName(partialPath)!),
            path => Path.GetFileName(path).StartsWith("openclaw-incoming-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelInstall_StageAccessDeniedKeepsSavedPartial()
    {
        using var temp = new TempDirectory();
        byte[] bytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(bytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        string directory = Path.GetDirectoryName(partialPath)!;
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(partialPath, bytes[..4]);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyFailBufferedStageWrite = stream =>
        {
            Assert.Single(Directory.GetFiles(directory, "openclaw-incoming-*"));
            stream.Write(bytes);
            throw new UnauthorizedAccessException();
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            installer.InstallAsync(temp.Path, component, model, null, CancellationToken.None));

        Assert.False(File.Exists(modelPath));
        Assert.Empty(Directory.GetFiles(directory, "openclaw-incoming-*"));
        Assert.Equal(bytes[..4], await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_FullCacheOnRetryKeepsPrefixFromFirstRequest()
    {
        using var temp = new TempDirectory();
        byte[] bytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(bytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            if (++requests == 1)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ThrowAfterPrefixStream(bytes, 4)),
                };

            Assert.Equal("bytes=4-", request.Headers.Range?.ToString());
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var installer = new HuggingFaceModelInstaller(client, (_, _) => Task.CompletedTask, () => CacheRoot(temp.Path));
        installer.TestOnlyFailBufferedStageWrite = _ =>
            throw new IOException("Disk full.", unchecked((int)0x80070070));

        var error = await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            installer.InstallAsync(temp.Path, component, model, null, CancellationToken.None));

        Assert.Contains("Free disk space", error.Message, StringComparison.Ordinal);
        Assert.True(error.IsCacheFull);
        Assert.Equal(2, requests);
        Assert.False(File.Exists(modelPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(partialPath)!, "openclaw-incoming-*"));
        Assert.Equal(bytes[..4], await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_CancelDuringLengthlessReadKeepsPartialAndRemovesStage()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] kept = modelBytes[..4];
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, kept);
        using var cancel = new CancellationTokenSource();
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            var content = new StreamContent(new CancelAfterChunkStream(modelBytes, cancel));
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                cancel.Token));

        Assert.Equal(1, requests);
        Assert.Equal(kept, await File.ReadAllBytesAsync(partialPath));
        Assert.False(File.Exists(modelPath));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.GetDirectoryName(partialPath)!),
            path => Path.GetFileName(path).StartsWith("openclaw-incoming-", StringComparison.Ordinal));
    }

    private sealed class CancelAfterChunkStream : Stream
    {
        private readonly byte[] _payload;
        private readonly CancellationTokenSource _cancel;
        private bool _sentChunk;

        public CancelAfterChunkStream(byte[] payload, CancellationTokenSource cancel)
        {
            _payload = payload;
            _cancel = cancel;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadCore(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            ValueTask.FromResult(ReadCore(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadCore(Span<byte> buffer)
        {
            if (_sentChunk)
            {
                _cancel.Cancel();
                throw new OperationCanceledException(_cancel.Token);
            }

            int count = Math.Min(buffer.Length, _payload.Length);
            _payload.AsSpan(0, count).CopyTo(buffer);
            _sentChunk = true;
            return count;
        }
    }

    [Fact]
    public async Task ModelInstall_FailedAdditionalAssetPublicationKeepsDraftPartial()
    {
        using var temp = new TempDirectory();
        byte[] draftBytes = "verified-dflash-draft"u8.ToArray();
        byte[] kept = draftBytes[..4];
        var draftSource = new HuggingFaceRevisionSource("owner/draft-repo", new string('c', 40));
        var draftWeights = new PinnedArtifact(
            "test-model-dflash-draft",
            ArtifactRole.ModelWeights,
            draftSource,
            "draft.gguf",
            draftBytes.Length,
            new Sha256Digest(Sha256(draftBytes)));
        string cacheRoot = CacheRoot(temp.Path);
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
            cacheRoot,
            draftSource.RepositoryId,
            draftSource.RevisionSha,
            draftWeights.RelativePath,
            out string draftModelPath,
            out string draftPartialPath,
            out string error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(draftPartialPath)!);
        await File.WriteAllBytesAsync(draftPartialPath, kept);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var content = new ByteArrayContent(draftBytes);
            content.Headers.ContentLength = null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        installer.TestOnlyBeforePublicationCheck = () =>
            throw new InvalidDataException(
                "The Hugging Face cache migration destination directory changed during promotion.");

        await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAdditionalAssetAsync(
            temp.Path,
            draftWeights,
            progress: null,
            CancellationToken.None));

        Assert.Equal(kept, await File.ReadAllBytesAsync(draftPartialPath));
        Assert.False(File.Exists(draftModelPath));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.GetDirectoryName(draftPartialPath)!),
            path => Path.GetFileName(path).StartsWith("openclaw-incoming-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelInstall_InvalidRangePreservesPreexistingPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, modelBytes[..4]);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(modelBytes[4..]),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                3,
                modelBytes.Length - 2,
                modelBytes.Length);
            return response;
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Equal(modelBytes[..4], await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_TransientFailurePreservesResumablePartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "a-model-large-enough-to-retry"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            long offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            var content = new StreamContent(new ThrowAfterPrefixStream(modelBytes[(int)offset..], 2));
            var response = new HttpResponseMessage(
                offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = content,
            };
            if (offset > 0)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    offset,
                    modelBytes.Length - 1,
                    modelBytes.Length);
            }
            return response;
        }));
        var installer = new HuggingFaceModelInstaller(
            client,
            (_, _) => Task.CompletedTask,
            () => CacheRoot(temp.Path));

        await Assert.ThrowsAsync<IOException>(() => installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None));

        Assert.True(File.Exists(partialPath));
        Assert.InRange(new FileInfo(partialPath).Length, 1, modelBytes.Length - 1);
    }

    [Fact]
    public async Task ModelInstall_VerifiedCompletePartialPromotesWithoutHttp()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, modelBytes);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not be used for a verified complete partial.")));

        await CreateModelInstaller(client, temp.Path).InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.False(File.Exists(partialPath));
    }

    [Fact]
    public async Task ModelInstall_MismatchedCompletePartialIsNotPromotedAndDownloadsFresh()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] mismatched = Enumerable.Repeat((byte)'x', modelBytes.Length).ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, mismatched);
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(modelBytes),
            };
        }));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None);

        Assert.Equal(1, requests);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.ModelPath));
        Assert.False(File.Exists(partialPath));
    }

    [Fact]
    public async Task ModelInstall_ReusesVerifiedSnapshotWithoutHttp()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, _) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
        await File.WriteAllBytesAsync(modelPath, modelBytes);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not be used for a verified snapshot.")));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(HuggingFaceModelInstallDisposition.ReusedVerified, result.Disposition);
        Assert.False(result.CreatedThisRun);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
    }

    [Fact]
    public async Task ModelInstall_ReusesVerifiedBlobByCopyingFromOpenHandle()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-blob-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        string cacheRoot = CacheRoot(temp.Path);
        HuggingFaceRevisionSource source = Assert.IsType<HuggingFaceRevisionSource>(
            model.Weights.Source);
        Assert.True(HuggingFaceHubCache.TryGetBlobPath(
            cacheRoot,
            source.RepositoryId,
            model.Weights.Sha256,
            out string blobPath,
            out string error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
        await File.WriteAllBytesAsync(blobPath, modelBytes);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not be used for a verified blob.")));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(HuggingFaceModelInstallDisposition.ReusedVerified, result.Disposition);
        Assert.True(result.CreatedThisRun);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.ModelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(blobPath));
    }

    [Fact]
    public async Task ModelInstall_NestedGgufPathCopiesIntoMatchingLegacySubfolder()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "nested-verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes, "sub/dir/model.gguf");
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        using var client = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(modelBytes),
        }));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(modelPath, result.ModelPath);
        Assert.EndsWith(
            Path.Combine("sub", "dir", "model.gguf"),
            result.LegacyModelPath,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
        Assert.False(File.Exists(partialPath));
    }


    [SetupCrossVolumeFact]
    public async Task ModelInstall_MaterializesLegacyCompatibilityCopyAcrossConfiguredVolume()
    {
        string configuredRoot = Environment.GetEnvironmentVariable("OPENCLAW_TEST_HF_CACHE_ROOT")!;
        using var temp = new TempDirectory();
        string cacheRoot = Path.Combine(
            Path.GetFullPath(configuredRoot),
            $"openclaw-model-install-{Guid.NewGuid():N}");
        Assert.False(string.Equals(
            Path.GetPathRoot(temp.Path),
            Path.GetPathRoot(cacheRoot),
            StringComparison.OrdinalIgnoreCase));
        byte[] modelBytes = "verified-cross-volume-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        using var client = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(modelBytes),
            }));
        var installer = new HuggingFaceModelInstaller(
            client,
            (_, _) => Task.CompletedTask,
            () => cacheRoot);
        try
        {
            HuggingFaceModelInstallResult result = await installer.InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None);

            Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.ModelPath));
            Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.LegacyModelPath!));
            Assert.NotEqual(
                Path.GetPathRoot(result.ModelPath),
                Path.GetPathRoot(result.LegacyModelPath));
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
                Directory.Delete(cacheRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ModelInstall_RejectsMismatchedDestinationWithoutChangingIt()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] mismatched = Enumerable.Repeat((byte)'x', modelBytes.Length).ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, _) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
        await File.WriteAllBytesAsync(modelPath, mismatched);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not replace a mismatched shared artifact.")));

        HuggingFaceModelInstallException error = await Assert.ThrowsAsync<HuggingFaceModelInstallException>(
            () => CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
        Assert.Equal(mismatched, await File.ReadAllBytesAsync(modelPath));
    }

    [Fact]
    public async Task ModelInstall_ReplacesMismatchedAppOwnedCompatibilityCopy()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        byte[] mismatched = Enumerable.Repeat((byte)'x', modelBytes.Length).ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, _) = ResolveModelPaths(temp.Path, component, model);
        Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
        await File.WriteAllBytesAsync(modelPath, modelBytes);
        Assert.True(LocalAiPathPolicy.TryResolve(
            temp.Path,
            component,
            out LocalAiSetupPaths setupPaths,
            out string error), error);
        var source = Assert.IsType<HuggingFaceRevisionSource>(model.Weights.Source);
        Assert.True(LocalAiPathPolicy.TryGetModelPaths(
            setupPaths,
            source.RepositoryId,
            source.RevisionSha,
            model.Weights.RelativePath,
            out string legacyModelPath,
            out _,
            out error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyModelPath)!);
        await File.WriteAllBytesAsync(legacyModelPath, mismatched);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not run when the cache artifact is verified.")));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(legacyModelPath));
        Assert.Equal(legacyModelPath, result.LegacyModelPath);
        Assert.True(result.LegacyCreatedThisRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelInstall_RejectsCacheRootInsideManagedInstallTree(bool useDescendant)
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        string managedRoot = new LocalAiPaths(temp.Path).RootDirectory;
        string cacheRoot = useDescendant
            ? Path.Combine(managedRoot, "shared-hf-cache")
            : managedRoot;
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not run for an unsafe cache root.")));
        var installer = new HuggingFaceModelInstaller(
            client,
            (_, _) => Task.CompletedTask,
            () => cacheRoot);

        HuggingFaceModelInstallException error =
            await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
                installer.InstallAsync(
                    temp.Path,
                    component,
                    model,
                    progress: null,
                    CancellationToken.None));

        Assert.Contains("must be outside", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(cacheRoot));
    }

    [Fact]
    public async Task ModelInstall_RejectsCacheRootAliasToManagedInstallTree()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        string managedRoot = new LocalAiPaths(temp.Path).RootDirectory;
        Directory.CreateDirectory(managedRoot);
        string cacheAlias = Path.Combine(temp.Path, "hf-cache-alias");
        CreateJunction(cacheAlias, managedRoot);
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not run for an aliased cache root.")));
        var installer = new HuggingFaceModelInstaller(
            client,
            (_, _) => Task.CompletedTask,
            () => cacheAlias);
        try
        {
            HuggingFaceModelInstallException error =
                await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
                    installer.InstallAsync(
                        temp.Path,
                        component,
                        model,
                        progress: null,
                        CancellationToken.None));

            Assert.Contains("must be outside", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(managedRoot));
        }
        finally
        {
            if (Directory.Exists(cacheAlias))
                Directory.Delete(cacheAlias);
        }
    }

    internal sealed class SetupCrossVolumeFactAttribute : FactAttribute
    {
        public SetupCrossVolumeFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("OPENCLAW_TEST_HF_CACHE_ROOT")))
            {
                Skip = "Set OPENCLAW_TEST_HF_CACHE_ROOT to a directory on a distinct volume.";
            }
        }
    }

    [Fact]
    public async Task ModelInstall_RollbackPreservesVerifiedSharedCacheArtifact()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        using var client = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(modelBytes),
            }));
        HuggingFaceModelInstaller installer = CreateModelInstaller(client, temp.Path);
        HuggingFaceModelInstallResult result = await installer.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);

        installer.RemoveInstalledModel(temp.Path, result);

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.ModelPath));
        Assert.False(File.Exists(result.LegacyModelPath));
    }

    [Fact]
    public async Task ModelInstall_ConcurrentWriterFailsClosedAndWinnerRemainsVerified()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-concurrent-model"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstClient = new HttpClient(new AsyncDelegateHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(
                    new BlockingReadStream(modelBytes, entered, release)),
            })));
        using var secondClient = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("The losing writer must not start another download.")));
        HuggingFaceModelInstaller firstInstaller = CreateModelInstaller(firstClient, temp.Path);
        HuggingFaceModelInstaller secondInstaller = CreateModelInstaller(secondClient, temp.Path);

        Task<HuggingFaceModelInstallResult> winner = firstInstaller.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<IOException>(() => secondInstaller.InstallAsync(
            temp.Path,
            component,
            model,
            progress: null,
            CancellationToken.None));

        release.SetResult();
        HuggingFaceModelInstallResult result = await winner;
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(result.ModelPath));
    }

    [Fact]
    public async Task ModelInstall_PromotionRaceAcceptsValidWinnerAndPreservesPreexistingPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-promotion-winner"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        byte[] prefix = modelBytes[..5];
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, prefix);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new EofCallbackStream(
                    modelBytes[prefix.Length..],
                    () => File.WriteAllBytes(modelPath, modelBytes))),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                prefix.Length,
                modelBytes.Length - 1,
                modelBytes.Length);
            return response;
        }));

        HuggingFaceModelInstallResult result = await CreateModelInstaller(client, temp.Path)
            .InstallAsync(temp.Path, component, model, progress: null, CancellationToken.None);

        Assert.Equal(HuggingFaceModelInstallDisposition.ReusedVerified, result.Disposition);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(modelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(partialPath));
    }

    [Fact]
    public async Task ModelInstall_PromotionRaceWithoutValidWinnerPreservesPreexistingPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-promotion-failure"u8.ToArray();
        byte[] mismatched = Enumerable.Repeat((byte)'x', modelBytes.Length).ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (string modelPath, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        byte[] prefix = modelBytes[..5];
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, prefix);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new EofCallbackStream(
                    modelBytes[prefix.Length..],
                    () => File.WriteAllBytes(modelPath, mismatched))),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                prefix.Length,
                modelBytes.Length - 1,
                modelBytes.Length);
            return response;
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(partialPath));
        Assert.Equal(mismatched, await File.ReadAllBytesAsync(modelPath));
    }

    [Fact]
    public async Task ModelInstall_ResumedDigestMismatchPreservesPreexistingPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-resume-digest"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        byte[] prefix = modelBytes[..5];
        byte[] badRemainder = Enumerable.Repeat(
            (byte)'x',
            modelBytes.Length - prefix.Length).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, prefix);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(badRemainder),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                prefix.Length,
                modelBytes.Length - 1,
                modelBytes.Length);
            return response;
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        byte[] preserved = await File.ReadAllBytesAsync(partialPath);
        Assert.Equal(modelBytes.Length, preserved.Length);
        Assert.Equal(prefix, preserved[..prefix.Length]);
    }

    [Fact]
    public async Task ModelInstall_OversizedResponsePreservesPreexistingPartial()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-oversized-response"u8.ToArray();
        LocalModelInfo model = CreateModel(modelBytes);
        LocalAiComponentIdentity component = TestComponent();
        (_, string partialPath) = ResolveModelPaths(temp.Path, component, model);
        byte[] prefix = modelBytes[..5];
        byte[] oversized = [.. modelBytes[prefix.Length..], (byte)'!'];
        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        await File.WriteAllBytesAsync(partialPath, prefix);
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new MemoryStream(oversized)),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                prefix.Length,
                modelBytes.Length - 1,
                modelBytes.Length);
            return response;
        }));

        await Assert.ThrowsAsync<HuggingFaceModelInstallException>(() =>
            CreateModelInstaller(client, temp.Path).InstallAsync(
                temp.Path,
                component,
                model,
                progress: null,
                CancellationToken.None));

        byte[] preserved = await File.ReadAllBytesAsync(partialPath);
        Assert.Equal(prefix, preserved);
    }

    [Fact]
    public async Task RuntimeInstall_ReplacesExactUnclaimedCatalogDirectory()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        LocalAiComponentIdentity component = LlamaRuntimeInstaller.Component(runtime);
        Assert.True(LocalAiPathPolicy.TryResolve(temp.Path, component, out LocalAiSetupPaths paths, out _));
        Directory.CreateDirectory(paths.InstallDirectory);
        await File.WriteAllTextAsync(Path.Combine(paths.InstallDirectory, "orphan.txt"), "orphan");
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            byte[] bytes = request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? binaryZip
                : dependencyZip;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client),
            new ValidRuntimeInspector());

        LlamaRuntimeInstallResult result = await installer.InstallAsync(
            temp.Path,
            runtime,
            progress: null,
            CancellationToken.None);

        Assert.True(result.CreatedThisRun);
        Assert.False(File.Exists(Path.Combine(paths.InstallDirectory, "orphan.txt")));
        Assert.True(File.Exists(Path.Combine(paths.InstallDirectory, "llama-server.exe")));
    }

    [Fact]
    public async Task RuntimeInstall_FollowsOnlyApprovedGithubReleaseRedirects()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        var observedHosts = new List<string>();
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            observedHosts.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri(
                    $"https://release-assets.githubusercontent.com{request.RequestUri.AbsolutePath}");
                return redirect;
            }

            byte[] bytes = request.RequestUri.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? binaryZip
                : dependencyZip;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client),
            new ValidRuntimeInspector());

        await installer.InstallAsync(temp.Path, runtime, progress: null, CancellationToken.None);

        Assert.Equal(
            ["github.com", "release-assets.githubusercontent.com", "github.com", "release-assets.githubusercontent.com"],
            observedHosts);
    }

    [Fact]
    public async Task RuntimeInstall_RejectsRedirectToUntrustedHostBeforeRequest()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        var requestCount = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requestCount++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri("https://example.invalid/runtime.zip");
            return redirect;
        }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client),
            new ValidRuntimeInspector());

        LocalAiArtifactInstallException exception = await Assert.ThrowsAsync<LocalAiArtifactInstallException>(
            () => installer.InstallAsync(temp.Path, runtime, progress: null, CancellationToken.None));

        Assert.Contains("untrusted host", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task ArtifactInstall_RejectsPinnedZipUnsafeEntryNameWithoutWritingOutsideRoot()
    {
        using var temp = new TempDirectory();
        byte[] archiveBytes = CreateZip(
            ("safe.txt", "safe"u8.ToArray()),
            ("../../../outside.txt", "outside"u8.ToArray()));
        var archive = new LocalAiPinnedArchive(
            "runtime.zip",
            new Uri("https://github.com/owner/repo/releases/download/v1/runtime.zip"),
            archiveBytes.Length,
            Sha256(archiveBytes));
        using var client = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));
        var extractionProgress = new List<LocalAiArtifactInstallProgress>();
        var installer = new LocalAiArtifactInstaller(client);
        installer.ProgressChanged += (_, value) => extractionProgress.Add(value);
        string outsidePath = Path.Combine(temp.Path, "outside.txt");

        LocalAiArtifactInstallException exception =
            await Assert.ThrowsAsync<LocalAiArtifactInstallException>(() =>
                installer.InstallAsync(
                    temp.Path,
                    TestComponent(),
                    [archive],
                    progress: null,
                    CancellationToken.None));

        Assert.Contains("unsafe path segment", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            extractionProgress,
            value => value.Phase == LocalAiArtifactInstallPhase.Extracting && value.Completed == 1);
        Assert.False(File.Exists(outsidePath));
        Assert.True(LocalAiPathPolicy.TryResolve(
            temp.Path,
            TestComponent(),
            out LocalAiSetupPaths paths,
            out string pathError), pathError);
        Assert.False(Directory.Exists(paths.InstallDirectory));
        Assert.Empty(Directory.EnumerateFiles(paths.RootDirectory, "safe.txt", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingDirectory));
    }

    [Theory]
    [InlineData((int)FileAttributes.ReparsePoint, "reparse point")]
    [InlineData(unchecked((int)0xA1FF0000), "symbolic link")]
    public async Task ArtifactInstall_RejectsLinkEntryAndCleansEarlierExtraction(
        int externalAttributes,
        string expectedError)
    {
        using var temp = new TempDirectory();
        byte[] archiveBytes = CreateZip(
            ("safe.txt", "safe"u8.ToArray(), 0),
            ("linked.txt", "target.txt"u8.ToArray(), externalAttributes));
        var archive = new LocalAiPinnedArchive(
            "runtime.zip",
            new Uri("https://github.com/owner/repo/releases/download/v1/runtime.zip"),
            archiveBytes.Length,
            Sha256(archiveBytes));
        using var client = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));
        var extractionProgress = new List<LocalAiArtifactInstallProgress>();
        var installer = new LocalAiArtifactInstaller(client);
        installer.ProgressChanged += (_, value) => extractionProgress.Add(value);

        LocalAiArtifactInstallException exception =
            await Assert.ThrowsAsync<LocalAiArtifactInstallException>(() =>
                installer.InstallAsync(
                    temp.Path,
                    TestComponent(),
                    [archive],
                    progress: null,
                    CancellationToken.None));

        Assert.Contains(expectedError, exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            extractionProgress,
            value => value.Phase == LocalAiArtifactInstallPhase.Extracting && value.Completed == 1);
        Assert.True(LocalAiPathPolicy.TryResolve(
            temp.Path,
            TestComponent(),
            out LocalAiSetupPaths paths,
            out string pathError), pathError);
        Assert.False(Directory.Exists(paths.InstallDirectory));
        Assert.Empty(Directory.EnumerateFiles(paths.RootDirectory, "safe.txt", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFileSystemEntries(paths.StagingDirectory));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("..\\outside.txt")]
    public void ArchiveDestination_RejectsTraversalWithEitherSeparator(string entryName)
    {
        using var temp = new TempDirectory();
        string stagingDirectory = Path.Combine(temp.Path, "staging");

        bool resolved = LocalAiPathPolicy.TryResolveArchiveEntryDestination(
            stagingDirectory,
            entryName,
            out string destinationPath,
            out string error);

        Assert.False(resolved);
        Assert.Empty(destinationPath);
        Assert.Contains("escapes its staging directory", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ArchiveDestination_RejectsCanonicalizedPrefixCollision()
    {
        using var temp = new TempDirectory();
        string stagingDirectory = Path.Combine(temp.Path, "staging");

        bool resolved = LocalAiPathPolicy.TryResolveArchiveEntryDestination(
            stagingDirectory,
            "../staging-sibling/outside.txt",
            out string destinationPath,
            out string error);

        Assert.False(resolved);
        Assert.Empty(destinationPath);
        Assert.Contains("escapes its staging directory", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ArchiveDestination_RejectsRootedPath()
    {
        using var temp = new TempDirectory();
        string stagingDirectory = Path.Combine(temp.Path, "staging");
        string rootedEntry = Path.Combine(
            Path.GetPathRoot(temp.Path)!,
            $"openclaw-rooted-{Guid.NewGuid():N}.txt");

        bool resolved = LocalAiPathPolicy.TryResolveArchiveEntryDestination(
            stagingDirectory,
            rootedEntry,
            out string destinationPath,
            out string error);

        Assert.False(resolved);
        Assert.Empty(destinationPath);
        Assert.Contains("escapes its staging directory", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ArchiveDestination_RejectsDescendantJunction()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        string stagingDirectory = Path.Combine(temp.Path, "staging");
        Directory.CreateDirectory(stagingDirectory);
        string junction = Path.Combine(stagingDirectory, "linked");
        CreateJunction(junction, outside.Path);
        try
        {
            bool resolved = LocalAiPathPolicy.TryResolveArchiveEntryDestination(
                stagingDirectory,
                "linked/outside.txt",
                out string destinationPath,
                out string error);

            Assert.False(resolved);
            Assert.Empty(destinationPath);
            Assert.Contains("reparse point", error, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction);
        }
    }

    [Fact]
    public void ArchiveDestination_ResolvesValidNestedEntry()
    {
        using var temp = new TempDirectory();
        string stagingDirectory = Path.Combine(temp.Path, "staging");

        bool resolved = LocalAiPathPolicy.TryResolveArchiveEntryDestination(
            stagingDirectory,
            "bin/tools/llama-server.exe",
            out string destinationPath,
            out string error);

        Assert.True(resolved, error);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(stagingDirectory, "bin", "tools", "llama-server.exe")),
            destinationPath);
        Assert.Empty(error);
    }

    [Fact]
    public async Task Reconciler_ReusesOnlyMatchingManifestWithoutMutation()
    {
        using var temp = new TempDirectory();
        // Pin the hub cache to an empty directory. This asserts that a matching receipt is
        // reused untouched; with the ambient user cache it would instead depend on whether
        // that cache happens to already hold the default model, which legitimately triggers
        // the schema-3 to schema-4 migration and rewrites the receipt.
        using var environment = new EnvironmentScope("HF_HUB_CACHE", CacheRoot(temp.Path));
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, gpuId);
        var paths = new LocalAiPaths(temp.Path);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);
        byte[] original = await File.ReadAllBytesAsync(paths.ManifestPath);
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new AcceptingModelVerifier());

        LocalAiReconcileResult result = await reconciler.ReconcileAsync(
            temp.Path,
            plan,
            gpuId,
            CancellationToken.None);

        Assert.True(result.Reused);
        Assert.False(result.RuntimeInstall!.CreatedThisRun);
        Assert.False(result.ModelInstall!.CreatedThisRun);
        Assert.Equal(original, await File.ReadAllBytesAsync(paths.ManifestPath));
    }

    [Fact]
    public async Task Reconciler_StagesVcRuntimeForExistingInstall_WithoutMutatingReceipt()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDirectory();
        using var app = new TempDirectory();
        using var environment = new EnvironmentScope("HF_HUB_CACHE", CacheRoot(temp.Path));
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, gpuId);
        var paths = new LocalAiPaths(temp.Path);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);
        LocalAiResolvedInstall install = new LocalAiManifestStore(paths).ResolveAndValidate(manifest);
        Directory.CreateDirectory(Path.GetDirectoryName(install.ExecutablePath)!);
        foreach (string fileName in LocalAiVcRuntimeStager.RequiredFiles)
            await File.WriteAllTextAsync(Path.Combine(app.Path, fileName), fileName);
        byte[] original = await File.ReadAllBytesAsync(paths.ManifestPath);

        var reconciler = new LocalAiInstallReconciler(
            new VcRuntimeAssertingInspector(),
            new AcceptingModelVerifier(),
            vcRuntimeStager: new LocalAiVcRuntimeStager(app.Path));

        LocalAiReconcileResult result = await reconciler.ReconcileAsync(
            temp.Path,
            plan,
            gpuId,
            CancellationToken.None);

        Assert.True(result.Reused);
        Assert.Equal(original, await File.ReadAllBytesAsync(paths.ManifestPath));
        Assert.All(
            LocalAiVcRuntimeStager.RequiredFiles,
            fileName => Assert.Equal(
                fileName,
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(install.ExecutablePath)!, fileName))));
    }

    [Fact]
    public async Task ReadOnlyInspection_DoesNotStageVcRuntime()
    {
        using var temp = new TempDirectory();
        using var app = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, "GPU-0");
        var paths = new LocalAiPaths(temp.Path);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);
        LocalAiResolvedInstall install = new LocalAiManifestStore(paths).ResolveAndValidate(manifest);
        string runtimeDirectory = Path.GetDirectoryName(install.ExecutablePath)!;
        Directory.CreateDirectory(runtimeDirectory);
        foreach (string fileName in LocalAiVcRuntimeStager.RequiredFiles)
            await File.WriteAllTextAsync(Path.Combine(app.Path, fileName), fileName);
        var reconciler = new LocalAiInstallReconciler(
            new VcRuntimeAbsentInspector(),
            new AcceptingModelVerifier(),
            vcRuntimeStager: new LocalAiVcRuntimeStager(app.Path));

        Assert.False(await reconciler.InspectAsync(install, CancellationToken.None));
        Assert.DoesNotContain(
            LocalAiVcRuntimeStager.RequiredFiles,
            fileName => File.Exists(Path.Combine(runtimeDirectory, fileName)));
    }

    [Fact]
    public async Task Reconciler_ExplicitlyMigratesAndAdoptsVerifiedSchemaFourReceipt()
    {
        using var temp = new TempDirectory();
        using var environment = new EnvironmentScope(
            "HF_HUB_CACHE",
            CacheRoot(temp.Path));
        byte[] modelBytes = "verified-reconcile-model"u8.ToArray();
        byte[] runtimeZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("dependency.dll", "dependency"u8.ToArray()));
        LocalModelInfo model = CreateModel(modelBytes);
        LlamaRuntimeVariant runtime = CreateRuntime(runtimeZip, dependencyZip);
        var profile = new LocalInferenceRunProfile(
            "test-profile",
            128,
            KvCachePrecision.F16,
            KvCachePrecision.F16,
            KvCachePrecision.F16,
            KvCachePrecision.F16,
            runtimeWorkspaceBytes: 1);
        var plan = new LocalInferencePlan(
            runtime,
            model,
            profile,
            LocalInferenceModelSelectionOrigin.Default);
        var paths = new LocalAiPaths(temp.Path);
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, "GPU-0");
        string legacyModelPath = paths.ResolveContainedPath(manifest.ModelPath, "modelPath");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyModelPath)!);
        await File.WriteAllBytesAsync(legacyModelPath, modelBytes);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);

        LocalAiReconcileResult result = await new LocalAiInstallReconciler(
                new ValidRuntimeInspector(),
                new LocalAiModelFileVerifier())
            .ReconcileAsync(temp.Path, plan, "GPU-0", CancellationToken.None);

        LocalAiResolvedInstall resolved = Assert.IsType<LocalAiResolvedInstall>(
            result.ResolvedInstall);
        Assert.Equal(LocalAiInstallManifest.HubCacheReceiptSchemaVersion, resolved.Manifest.SchemaVersion);
        Assert.Equal(resolved.Manifest.CachedModelPath, resolved.ModelPath);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(resolved.ModelPath));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(legacyModelPath));
    }

    [Fact]
    public async Task Reconciler_RecoveryKeepsSchemaThreeReceiptAsRollbackBaselineAfterMigration()
    {
        using var temp = new TempDirectory();
        using var environment = new EnvironmentScope(
            "HF_HUB_CACHE",
            CacheRoot(temp.Path));
        byte[] modelBytes = "verified-recovery-model"u8.ToArray();
        byte[] runtimeZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("dependency.dll", "dependency"u8.ToArray()));
        LocalModelInfo model = CreateModel(modelBytes);
        LlamaRuntimeVariant runtime = CreateRuntime(runtimeZip, dependencyZip);
        var plan = new LocalInferencePlan(
            runtime,
            model,
            new LocalInferenceRunProfile(
                "test-profile",
                128,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                runtimeWorkspaceBytes: 1),
            LocalInferenceModelSelectionOrigin.Default);
        var paths = new LocalAiPaths(temp.Path);
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, "GPU-0");
        string legacyModelPath = paths.ResolveContainedPath(manifest.ModelPath, "modelPath");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyModelPath)!);
        await File.WriteAllBytesAsync(legacyModelPath, modelBytes);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);

        LocalAiReconcileResult result = await new LocalAiInstallReconciler(
                new ValidRuntimeInspector(),
                new LocalAiModelFileVerifier())
            .ReconcileAsync(
                temp.Path,
                plan,
                "GPU-0",
                CancellationToken.None,
                allowIncompleteInstallation: true);

        Assert.True(result.Reused);
        Assert.Equal(
            LocalAiInstallManifest.HubCacheReceiptSchemaVersion,
            result.ResolvedInstall?.Manifest.SchemaVersion);
        Assert.Equal(
            LocalAiInstallManifest.CurrentSchemaVersion,
            result.OriginalInstall?.Manifest.SchemaVersion);
        Assert.Equal(manifest.Endpoint, result.OriginalInstall?.Manifest.Endpoint);
    }

    [Fact]
    public async Task Reconciler_RecoveryRepairsMissingSchemaFourCompatibilityCopy()
    {
        using var temp = new TempDirectory();
        byte[] modelBytes = "verified-schema-four-recovery"u8.ToArray();
        byte[] runtimeZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("dependency.dll", "dependency"u8.ToArray()));
        LocalModelInfo model = CreateModel(modelBytes);
        LlamaRuntimeVariant runtime = CreateRuntime(runtimeZip, dependencyZip);
        var plan = new LocalInferencePlan(
            runtime,
            model,
            new LocalInferenceRunProfile(
                "test-profile",
                128,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                runtimeWorkspaceBytes: 1),
            LocalInferenceModelSelectionOrigin.Default);
        var paths = new LocalAiPaths(temp.Path);
        LocalAiInstallManifest legacyManifest = CreateManifest(temp.Path, plan, "GPU-0");
        HuggingFaceRevisionSource source =
            Assert.IsType<HuggingFaceRevisionSource>(plan.Model.Weights.Source);
        string cacheRoot = CacheRoot(temp.Path);
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
            cacheRoot,
            source.RepositoryId,
            source.RevisionSha,
            plan.Model.Weights.RelativePath,
            out string cachedModelPath,
            out _,
            out string error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(cachedModelPath)!);
        await File.WriteAllBytesAsync(cachedModelPath, modelBytes);
        LocalAiInstallManifest manifest = legacyManifest with
        {
            SchemaVersion = LocalAiInstallManifest.HubCacheReceiptSchemaVersion,
            ModelCacheRoot = cacheRoot,
            CachedModelPath = cachedModelPath,
        };
        await new LocalAiManifestStore(paths).SaveAsync(manifest);

        LocalAiReconcileResult result = await new LocalAiInstallReconciler(
                new ValidRuntimeInspector(),
                new LocalAiModelFileVerifier())
            .ReconcileAsync(
                temp.Path,
                plan,
                "GPU-0",
                CancellationToken.None,
                allowIncompleteInstallation: true);

        Assert.False(result.Reused);
        Assert.NotNull(result.OriginalInstall);
        Assert.NotNull(result.RuntimeInstall);
        Assert.Null(result.ModelInstall);
    }

    [Fact]
    public async Task Reconciler_IncompleteRuntimeReacquiresWithoutRecoveryModeOrModelDownload()
    {
        // Regression: recovery for a broken runtime (model + additional assets
        // still verified valid) must give the caller everything it needs to
        // persist a schema-5 manifest without re-downloading the already-
        // verified draft checkpoint -- AcquireLocalAiModelStep's "reuse the
        // verified model" skip only re-populates SetupContext from the
        // reconcile result, it never re-runs acquisition itself.
        using var temp = new TempDirectory();
        byte[] primaryBytes = "verified-dflash-primary"u8.ToArray();
        byte[] draftBytes = "verified-dflash-draft"u8.ToArray();
        var draftSource = new HuggingFaceRevisionSource("owner/draft-repo", new string('c', 40));
        var draftWeights = new PinnedArtifact(
            "test-model-dflash-draft",
            ArtifactRole.ModelWeights,
            draftSource,
            "draft.gguf",
            draftBytes.Length,
            new Sha256Digest(Sha256(draftBytes)));
        LocalModelInfo model = CreateModelWithDraft(primaryBytes, draftWeights);
        LlamaRuntimeVariant runtime = CreateRuntime(
            CreateZip(("llama-server.exe", "server"u8.ToArray())),
            CreateZip(("dependency.dll", "dependency"u8.ToArray())));
        var plan = new LocalInferencePlan(
            runtime,
            model,
            new LocalInferenceRunProfile(
                "test-profile",
                128,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                KvCachePrecision.F16,
                runtimeWorkspaceBytes: 1),
            LocalInferenceModelSelectionOrigin.Default);
        var paths = new LocalAiPaths(temp.Path);
        string cacheRoot = CacheRoot(temp.Path);
        var primarySource = Assert.IsType<HuggingFaceRevisionSource>(model.Weights.Source);
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
            cacheRoot,
            primarySource.RepositoryId,
            primarySource.RevisionSha,
            model.Weights.RelativePath,
            out string cachedModelPath,
            out _,
            out string error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(cachedModelPath)!);
        await File.WriteAllBytesAsync(cachedModelPath, primaryBytes);
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
            cacheRoot,
            draftSource.RepositoryId,
            draftSource.RevisionSha,
            draftWeights.RelativePath,
            out string cachedDraftPath,
            out _,
            out error), error);
        Directory.CreateDirectory(Path.GetDirectoryName(cachedDraftPath)!);
        await File.WriteAllBytesAsync(cachedDraftPath, draftBytes);

        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, "GPU-0") with
        {
            SchemaVersion = LocalAiInstallManifest.AdditionalAssetsSchemaVersion,
            ModelCacheRoot = cacheRoot,
            CachedModelPath = cachedModelPath,
            AdditionalModelAssets = ImmutableArray.Create(new LocalAiAssetReceipt
            {
                FileName = "draft.gguf",
                SourceUrl = draftWeights.DownloadUri.AbsoluteUri,
                SizeBytes = draftWeights.SizeBytes,
                Sha256 = draftWeights.Sha256.Value,
            }),
            AdditionalModelPaths = ImmutableArray.Create(cachedDraftPath),
        };
        await new LocalAiManifestStore(paths, () => cacheRoot).SaveAsync(manifest);

        LocalAiReconcileResult result = await new LocalAiInstallReconciler(
                new InvalidRuntimeInspector(),
                new AcceptingModelVerifier(),
                () => cacheRoot)
            .ReconcileAsync(
                temp.Path,
                plan,
                "GPU-0",
                CancellationToken.None);

        Assert.False(result.Reused);
        Assert.Null(result.RuntimeInstall);
        Assert.NotNull(result.ModelInstall);
        ImmutableArray<HuggingFaceAdditionalAssetInstallResult> additionalInstalls =
            result.AdditionalModelInstalls ?? ImmutableArray<HuggingFaceAdditionalAssetInstallResult>.Empty;
        HuggingFaceAdditionalAssetInstallResult draftInstall = Assert.Single(additionalInstalls);
        Assert.Equal(cachedDraftPath, draftInstall.ModelPath);
        Assert.False(draftInstall.CreatedThisRun);
    }

    [Theory]
    [InlineData(30, "inkling-2-mini-ud-iq3-xxs", "GPU-1")]
    [InlineData(45, "qwen4-35b-a3b-mtp-q4-k-m", "GPU-0")]
    public void DecemberAlphaReceipt_OnlyFormerQwen4SparkTiersBindTheRetiredRecipe(
        int sparkGiB, string expectedDefault, string expectedInstalledGpu)
    {
        var hardware = RepairHardware("arm64", sparkGiB);
        var fresh = LocalInferenceEligibility.Evaluate(hardware);
        var installed = LocalInferenceEligibility.EvaluateInstalled(hardware, "qwen4-35b-a3b-mtp-ud-q4-k-s");

        Assert.Equal(expectedDefault, fresh.Plan?.Model.Id);
        Assert.Equal("GPU-0", fresh.SelectedGpu?.StableId);
        Assert.Equal(expectedInstalledGpu, installed.SelectedGpu?.StableId);
        Assert.True(installed.CanOffer);
    }

    public enum RepairMode { GatewayRecovery, Pinned, HeadlessAutomatic, HeadlessNamed }

    [Theory]
    [InlineData("x64", 32, 131_072, 1_048_576, RepairMode.GatewayRecovery)]
    [InlineData("x64", 32, 131_072, 1_048_576, RepairMode.Pinned)]
    [InlineData("x64", 32, 131_072, 1_048_576, RepairMode.HeadlessAutomatic)]
    [InlineData("x64", 32, 131_072, 1_048_576, RepairMode.HeadlessNamed)]
    [InlineData("arm64", 45, 262_144, 262_144, RepairMode.GatewayRecovery)]
    [InlineData("arm64", 62, 262_144, 763_904, RepairMode.GatewayRecovery)]
    [InlineData("arm64", 62, 262_144, 763_904, RepairMode.Pinned)]
    [InlineData("arm64", 62, 262_144, 763_904, RepairMode.HeadlessAutomatic)]
    public async Task DecemberAlphaReceipt_BuildsOriginalQwen4LaunchPlanAndReusesAssetsForRuntimeUpgrade(
        string arch, int originalGiB, int context, int freshContext, RepairMode mode)
    {
        using var temp = new TempDirectory();
        string cache = CacheRoot(temp.Path);
        using var environment = new EnvironmentScope("HF_HUB_CACHE", cache);
        var paths = new LocalAiPaths(temp.Path);
        var store = new LocalAiManifestStore(paths);
        LocalAiInstallManifest receipt = DecemberAlphaReceipt(cache, arch, context);
        await store.SaveAsync(receipt);
        LocalAiResolvedInstall installed = Assert.IsType<LocalAiResolvedInstall>(await store.LoadAsync());

        var launch = LlamaServerRouterConfiguration.Build(paths, installed);
        Assert.Equal(receipt.ModelAlias, launch.ModelAlias);
        Assert.Contains($"model = {receipt.CachedModelPath}", launch.PresetContent);
        Assert.Contains($"spec-draft-model = {receipt.AdditionalModelPaths[0]}", launch.PresetContent);
        Assert.Contains($"ctx-size = {context}", launch.PresetContent);
        Assert.Contains("ubatch-size = 1024", launch.PresetContent);
        Assert.DoesNotContain("mmproj =", launch.PresetContent);

        var hardware = RepairHardware(arch, originalGiB);
        string currentRuntime = arch == "x64" ? LlamaRuntimeCatalog.X64RuntimeId : LlamaRuntimeCatalog.Arm64RuntimeId;
        if (arch == "arm64")
            Assert.Equal("GPU-0", LocalInferenceEligibility.EvaluateInstalled(hardware, receipt.ModelCatalogId).SelectedGpu?.StableId);
        await AssertRuntimeOnlyRepairAsync(temp.Path, installed, hardware, currentRuntime, mode);

        Assert.Equal(LocalInferenceSelectionFailureCode.UnknownModel,
            LocalInferenceEligibility.Evaluate(hardware, receipt.ModelCatalogId).SelectionFailureCode);
        var fresh = LocalInferenceEligibility.Evaluate(hardware).Plan!;
        Assert.Equal(currentRuntime, fresh.Runtime.Id);
        // The added 96 GiB card wins on x64. Spark keeps its own SKU-specific default.
        Assert.Equal(arch == "x64" ? "qwen4-35b-a3b-mtp-ud-q4-k-m" : "qwen4-35b-a3b-mtp-q4-k-m", fresh.Model.Id);
        Assert.Equal(freshContext, fresh.Profile.ContextTokens);
        Assert.True(fresh.Model.SupportsVision);
    }

    private static async Task AssertRuntimeOnlyRepairAsync(
        string directory, LocalAiResolvedInstall installed, HostHardwareInfo hardware, string currentRuntime,
        RepairMode mode)
    {
        var paths = new LocalAiPaths(directory);
        var receipt = installed.Manifest;
        var repair = RepairContext(directory, receipt, mode);
        var runtime = new LocalAiModelSwitcherTests.RecordingRuntimeAcquirer();
        using var modelClient = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("A runtime upgrade must not download model assets.")));
        var modelStep = new AcquireLocalAiModelStep(CreateModelInstaller(modelClient, directory));
        var reconciler = new LocalAiInstallReconciler(new ValidRuntimeInspector(), new AcceptingModelVerifier());
        var pipeline = new SetupPipeline(
        [
            new PreflightLocalAiHardwareStep(new FixedProbe(hardware)),
            new ReconcileLocalAiInstallationStep(reconciler),
            new AcquireLocalAiRuntimeStep(runtime),
            modelStep,
            new PersistLocalAiManifestStep(),
        ]);
        StepOutcome? modelOutcome = null;
        pipeline.StepProgress += (_, step) =>
        {
            if (step.StepId == modelStep.Id)
                modelOutcome = step.Outcome;
        };
        PipelineResult result = await pipeline.RunAsync(repair);

        Assert.True(result.Outcome == PipelineOutcome.Success, result.Message);
        Assert.Equal(currentRuntime, Assert.Single(runtime.Installs));
        Assert.Equal(StepOutcome.Skipped, modelOutcome);
        var original = mode == RepairMode.GatewayRecovery ? repair.LocalAiRecoveryOriginalInstall : repair.LocalAiUpgradeOriginalInstall;
        Assert.Equal(receipt.RuntimeId, original?.Manifest.RuntimeId);
        var upgraded = Assert.IsType<LocalAiResolvedInstall>(await new LocalAiManifestStore(paths).LoadAsync());
        Assert.Equal(currentRuntime, upgraded.Manifest.RuntimeId);
        Assert.Equal(receipt.SelectedGpuId, upgraded.Manifest.SelectedGpuId);
        Assert.Equal(receipt.CachedModelPath, upgraded.ModelPath);
        Assert.Equal(receipt.AdditionalModelPathsOrEmpty.ToArray(), upgraded.Manifest.AdditionalModelPathsOrEmpty.ToArray());
        Assert.Equal(LlamaServerRouterConfiguration.Build(paths, installed).PresetContent,
            LlamaServerRouterConfiguration.Build(paths, upgraded).PresetContent);

        var repeat = RepairContext(directory, upgraded.Manifest, mode);
        PipelineResult repeated = await pipeline.RunAsync(repeat);
        Assert.True(repeated.Outcome == PipelineOutcome.Success, repeated.Message);
        Assert.Equal(currentRuntime, Assert.Single(runtime.Installs));
        Assert.Equal(receipt.SelectedGpuId, repeat.LocalAiResolvedInstall?.Manifest.SelectedGpuId);
    }

    [Theory]
    [InlineData(0, LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete)]
    [InlineData(8, LocalInferenceEligibilityFailureCode.InsufficientGpuMemory)]
    public async Task DecemberAlphaReceipt_RepairRejectsMissingOrIneligibleRecordedGpu(
        int originalGiB, LocalInferenceEligibilityFailureCode expected)
    {
        using var temp = new TempDirectory();
        var paths = new LocalAiPaths(temp.Path);
        var receipt = DecemberAlphaReceipt(CacheRoot(temp.Path), "x64", 131_072);
        await new LocalAiManifestStore(paths).SaveAsync(receipt);
        var repair = RepairContext(temp.Path, receipt);
        var step = new PreflightLocalAiHardwareStep(new FixedProbe(RepairHardware("x64", originalGiB)));

        StepResult result = await step.ExecuteAsync(repair, CancellationToken.None);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Equal(expected, repair.LocalAiEligibility!.FailureCode);
        Assert.Null(repair.LocalAiPort);
    }

    private static SetupContext RepairContext(
        string directory, LocalAiInstallManifest receipt, RepairMode mode = RepairMode.GatewayRecovery)
    {
        var ctx = CreateContext(directory, confirmDestructive: false);
        if (mode == RepairMode.GatewayRecovery)
            ctx.Config.LocalAiRecoveryGatewayId = "test-gateway";
        ctx.Config.LocalAi.Enabled = true;
        if (mode != RepairMode.HeadlessAutomatic)
            ctx.Config.LocalAi.SelectedModelId = receipt.ModelCatalogId;
        if (mode is RepairMode.GatewayRecovery or RepairMode.Pinned)
            ctx.Config.LocalAi.InstalledReceiptModelId = receipt.ModelCatalogId;
        ctx.Config.LocalAi.Port = receipt.RequestedPort;
        return ctx;
    }

    [Fact]
    public async Task DecemberAlphaReceipt_RepairRejectsDifferentCpuArchitecture()
    {
        using var temp = new TempDirectory();
        var receipt = DecemberAlphaReceipt(CacheRoot(temp.Path), "arm64", 262_144);
        await new LocalAiManifestStore(new LocalAiPaths(temp.Path)).SaveAsync(receipt);
        var repair = RepairContext(temp.Path, receipt);
        var step = new PreflightLocalAiHardwareStep(new FixedProbe(RepairHardware("x64", 48)));

        StepResult result = await step.ExecuteAsync(repair, CancellationToken.None);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Null(repair.LocalAiPort);
    }

    [Fact]
    public async Task DecemberAlphaReceipt_RepairRejectsChangedDraftPinBeforeAcquisition()
    {
        using var temp = new TempDirectory();
        var receipt = DecemberAlphaReceipt(CacheRoot(temp.Path), "x64", 131_072);
        var draft = receipt.AdditionalModelAssets[0] with { Sha256 = new string('a', 64) };
        await new LocalAiManifestStore(new LocalAiPaths(temp.Path)).SaveAsync(receipt with
        {
            AdditionalModelAssets = receipt.AdditionalModelAssets.SetItem(0, draft),
        });
        var repair = RepairContext(temp.Path, receipt);
        var step = new PreflightLocalAiHardwareStep(new FixedProbe(RepairHardware("x64", 32)));

        StepResult result = await step.ExecuteAsync(repair, CancellationToken.None);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Contains("additional model asset receipts", Assert.IsType<InvalidDataException>(result.Error).Message);
        Assert.Null(repair.LocalAiPort);
    }

    private sealed class FixedProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    private static HostHardwareInfo RepairHardware(string arch, int originalGiB, string originalId = "GPU-0")
    {
        const long GiB = 1024L * 1024 * 1024;
        static GpuInfo Gpu(string name, string id, long memory) => new(
            GpuVendor.Nvidia, name, GpuVisibleMemoryBytes: memory, FreeGpuVisibleMemoryBytes: memory,
            DriverVersion: "616.00", CudaMajorVersion: 13, StableId: id);
        var gpus = new List<GpuInfo> { Gpu("NVIDIA RTX PRO 6000", "GPU-1", 96 * GiB) };
        if (originalGiB > 0)
            gpus.Add(Gpu(arch == "x64" ? "NVIDIA RTX 5090" : "NVIDIA RTX Spark N1X", originalId, originalGiB * GiB));
        return new HostHardwareInfo(
            arch == "x64" ? Architecture.X64 : Architecture.Arm64, 128 * GiB, 100 * GiB,
            gpus, VulkanAvailable: false, LocalAiDiskSpace: new(100 * GiB, 100 * GiB, SharesVolume: true));
    }

    [Fact]
    public async Task DecemberAlphaReceipt_UnchangedQwen38AlsoResolvesBeforeRuntimeRepair()
    {
        using var temp = new TempDirectory();
        string cache = CacheRoot(temp.Path);
        using var environment = new EnvironmentScope("HF_HUB_CACHE", cache);
        var paths = new LocalAiPaths(temp.Path);
        var store = new LocalAiManifestStore(paths);
        var plan = CatalogPlan();
        var runtime = DecemberAlphaReceipt(cache, "x64", plan.Profile.ContextTokens);
        var manifest = CreateManifest(temp.Path, plan, "GPU-0") with
        {
            SchemaVersion = 4,
            EngineVersion = runtime.EngineVersion,
            RuntimeId = runtime.RuntimeId,
            ExecutablePath = runtime.ExecutablePath,
            RuntimeAssets = runtime.RuntimeAssets,
            ModelCacheRoot = cache,
            CachedModelPath = Path.Combine(cache, "models--unsloth--Qwen3.8-27B-GGUF", "snapshots",
                "313447f257f7ebde0b968e4778feef774546ed81", "Qwen3.8-27B-UD-Q4_K_M.gguf"),
        };
        await store.SaveAsync(manifest);
        var installed = Assert.IsType<LocalAiResolvedInstall>(await store.LoadAsync());
        Assert.Equal("qwen3.8-27b-mtp-ud-q4-k-m", LlamaServerRouterConfiguration.Build(paths, installed).ModelAlias);

        await AssertRuntimeOnlyRepairAsync(temp.Path, installed, RepairHardware("x64", 48),
            LlamaRuntimeCatalog.X64RuntimeId, RepairMode.GatewayRecovery);
    }

    // Independent schema-5 pins from v2026.12.10-alpha.1 and .3, not the catalog under test.
    private static LocalAiInstallManifest DecemberAlphaReceipt(string cache, string arch, int context)
    {
        const string model = "qwen4-35b-a3b-mtp-ud-q4-k-s";
        const string repo = "unsloth/Qwen4-35B-A3B-GGUF";
        const string revision = "85a51187d937d87d799be9a10fa30732ee31432c";
        const string hub = $"https://huggingface.co/{repo}/resolve/{revision}/";
        const string release = "https://github.com/ggml-org/llama.cpp/releases/download/b13001/";
        const string first = "UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00001-of-00002.gguf";
        const string second = "UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00002-of-00002.gguf";
        const string draft = "MTP/mtp-Qwen4-35B-A3B-Q8_0.gguf";
        string snapshot = Path.Combine(cache, "models--unsloth--Qwen4-35B-A3B-GGUF", "snapshots", revision);
        string Cached(string path) => Path.Combine(snapshot, path.Replace('/', Path.DirectorySeparatorChar));
        static LocalAiAssetReceipt Asset(string url, long size, string hash) => new()
        {
            FileName = Path.GetFileName(new Uri(url).AbsolutePath), SourceUrl = url, SizeBytes = size, Sha256 = hash,
        };

        return new LocalAiInstallManifest
        {
            SchemaVersion = 5,
            EngineVersion = "b13001",
            Architecture = arch,
            RuntimeId = $"b13001-cuda13-{arch}",
            SelectedGpuId = "GPU-0",
            ExecutablePath = Path.Combine("engines", "llama-server", "b13001", $"win-{arch}", "llama-server.exe"),
            RuntimeAssets =
            [
                Asset($"{release}llama-b13001-bin-win-cuda-13.5-{arch}.zip", arch == "x64" ? 234_802_716 : 221_923_892,
                    arch == "x64" ? "e51be2be232505f4c94e715af428cb72d948cc605b04d8acd87701941086ffd0"
                                  : "65437c507716b65eacc2ee8fd559fb57c819c019ffd21a12272933303b7f95ed"),
                Asset($"{release}cudart-llama-bin-win-cuda-13.5-{arch}.zip", arch == "x64" ? 426_314_199 : 278_821_062,
                    arch == "x64" ? "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba"
                                  : "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca"),
            ],
            ModelCatalogId = model,
            ModelAlias = model,
            ModelId = $"{repo}@{revision}",
            ModelPath = Path.Combine("models", repo, revision, first).Replace('/', Path.DirectorySeparatorChar),
            ModelCacheRoot = cache,
            CachedModelPath = Cached(first),
            ModelAsset = Asset($"{hub}{first}?download=true", 22_655_508_576,
                "2c7ff82385a3c49321cc38c45f9f69b637d896237ee9d8111c3dbe7b6c5e79df"),
            AdditionalModelAssets =
            [
                Asset($"{hub}{draft}?download=true", 2_006_805_984,
                    "397b01d27efe1fc0f3f53bafb33f9d4f065cb1c22d7e4b5d042823e03b571f89"),
                Asset($"{hub}{second}?download=true", 11_520_258_240,
                    "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4"),
            ],
            AdditionalModelPaths = [Cached(draft), Cached(second)],
            ContextLength = context,
        };
    }

    [Fact]
    public async Task Reconciler_UpgradesRetiredRuntimeReceiptInsteadOfFailingSetup()
    {
        // An install recorded before the runtime bump must upgrade, not end setup with an
        // uninstall instruction. The runtime is dropped so the acquirer installs the new
        // pin; the verified model is kept so an upgrade does not re-download it.
        using var temp = new TempDirectory();
        using var environment = new EnvironmentScope("HF_HUB_CACHE", CacheRoot(temp.Path));
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        var paths = new LocalAiPaths(temp.Path);
        LlamaRuntimeVariant retired = LlamaRuntimeCatalog.FindInstalled("b10655-cuda13-x64")!;
        LocalAiInstallManifest manifest = CreateRetiredManifest(temp.Path, plan, gpuId);
        await new LocalAiManifestStore(paths).SaveAsync(manifest);
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new AcceptingModelVerifier());

        LocalAiReconcileResult result = await reconciler.ReconcileAsync(
            temp.Path,
            plan,
            gpuId,
            CancellationToken.None);

        Assert.False(result.Reused);
        Assert.Null(result.RuntimeInstall);
        Assert.NotNull(result.ModelInstall);
        Assert.NotNull(result.OriginalInstall);
        Assert.Equal(retired.ReleaseTag, result.OriginalInstall!.Manifest.EngineVersion);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "after-reconcile")]
    [InlineData(true, "after-reconcile")]
    [InlineData(false, "after-persist")]
    [InlineData(true, "after-persist")]
    public async Task RuntimeUpgrade_MigratesModelAndRestoresOriginalReceiptOnFailure(
        bool usesHubCache,
        string? failureStage)
    {
        using var temp = new TempDirectory();
        string cacheRoot = CacheRoot(temp.Path);
        byte[] modelBytes = "verified-upgrade-model"u8.ToArray();
        byte[] runtimeZip = CreateZip(("llama-server.exe", "new-server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("dependency.dll", "dependency"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(runtimeZip, dependencyZip);
        LocalInferencePlan plan = CatalogPlan() with
        {
            Runtime = runtime,
            Model = CreateModel(modelBytes),
        };
        var paths = new LocalAiPaths(temp.Path);
        var store = new LocalAiManifestStore(paths, () => cacheRoot);
        LocalAiInstallManifest manifest = CreateRetiredManifest(temp.Path, plan, "GPU-0") with
        {
            GatewayFallbackModel = "openai/gpt-5",
        };
        string oldExecutable = paths.ResolveContainedPath(manifest.ExecutablePath, "executable");
        Directory.CreateDirectory(Path.GetDirectoryName(oldExecutable)!);
        await File.WriteAllTextAsync(oldExecutable, "old-server");
        string legacyModel = paths.ResolveContainedPath(manifest.ModelPath, "model");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyModel)!);
        await File.WriteAllBytesAsync(legacyModel, modelBytes);
        await store.SaveAsync(manifest);
        if (usesHubCache)
            manifest = (await store.MigrateLegacyModelToHubCacheAsync())!.Manifest;
        byte[] originalReceipt = await File.ReadAllBytesAsync(paths.ManifestPath);

        var context = CreateContext(temp.Path, confirmDestructive: false);
        context.Config.LocalAi.Enabled = true;
        context.Config.RollbackOnFailure = true;
        context.LocalAiPort = manifest.RequestedPort;
        context.LocalAiEligibility = new LocalInferenceEligibilityResult(
            LocalInferenceEligibilityStatus.Eligible,
            LocalInferenceEligibilityFailureCode.None,
            LocalInferenceSelectionFailureCode.None,
            plan,
            new GpuInfo(GpuVendor.Nvidia, "Test GPU", StableId: "GPU-0"),
            RequiredTotalMemoryBytes: 0,
            DetectedTotalMemoryBytes: 0,
            RequiredFreeMemoryBytes: 0,
            AvailableFreeMemoryBytes: 0);
        int runtimeDownloads = 0;
        using var runtimeClient = new HttpClient(new DelegateHandler(request =>
        {
            runtimeDownloads++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(
                    request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                        ? runtimeZip
                        : dependencyZip),
            };
        }));
        using var modelClient = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("Upgrade must not download the verified primary model.")));
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(), new LocalAiModelFileVerifier(), () => cacheRoot);
        string? cachedModel = null;
        string? newExecutable = null;
        var pipeline = new SetupPipeline(
        [
            new ReconcileLocalAiInstallationStep(reconciler),
            new UpgradeCheckpointStep("after-reconcile", ctx =>
            {
                Assert.Null(ctx.LocalAiRecoveryOriginalInstall);
                Assert.Equal(manifest.SchemaVersion, ctx.LocalAiUpgradeOriginalInstall?.Manifest.SchemaVersion);
                Assert.Equal(oldExecutable, ctx.LocalAiUpgradeOriginalInstall?.ExecutablePath);
                Assert.Equal(cacheRoot, ctx.LocalAiModelInstall?.CacheRoot);
                cachedModel = ctx.LocalAiModelInstall!.ModelPath;
                return failureStage == "after-reconcile";
            }),
            new AcquireLocalAiRuntimeStep(new LlamaRuntimeInstaller(
                new LocalAiArtifactInstaller(runtimeClient), new ValidRuntimeInspector())),
            new AcquireLocalAiModelStep(CreateModelInstaller(modelClient, temp.Path)),
            new PersistLocalAiManifestStep(),
            new UpgradeCheckpointStep("after-persist", ctx =>
            {
                LocalAiResolvedInstall upgraded = Assert.IsType<LocalAiResolvedInstall>(ctx.LocalAiResolvedInstall);
                Assert.Equal(LlamaRuntimeCatalog.ReleaseTag, upgraded.Manifest.EngineVersion);
                Assert.Equal(LocalAiInstallManifest.HubCacheReceiptSchemaVersion, upgraded.Manifest.SchemaVersion);
                Assert.Equal(cacheRoot, upgraded.Manifest.ModelCacheRoot);
                Assert.Equal(cachedModel, upgraded.ModelPath);
                Assert.Equal(manifest.InstalledAtUtc, upgraded.Manifest.InstalledAtUtc);
                Assert.Equal(manifest.GatewayFallbackModel, upgraded.Manifest.GatewayFallbackModel);
                Assert.Null(upgraded.Endpoint);
                newExecutable = upgraded.ExecutablePath;
                Assert.True(File.Exists(newExecutable));
                return failureStage == "after-persist";
            }),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.True(
            result.Outcome == (failureStage is null ? PipelineOutcome.Success : PipelineOutcome.Failed),
            result.Message);
        Assert.Equal(failureStage, result.FailedStepId);
        if (failureStage is not null)
            Assert.Equal("Injected upgrade failure.", result.Message);
        Assert.Equal(failureStage == "after-reconcile" ? 0 : 2, runtimeDownloads);
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(cachedModel!));
        Assert.Equal(modelBytes, await File.ReadAllBytesAsync(legacyModel));
        Assert.Equal("old-server", await File.ReadAllTextAsync(oldExecutable));
        LocalAiResolvedInstall persisted = (await store.LoadAsync())!;
        if (failureStage is null)
        {
            Assert.Equal(newExecutable, persisted.ExecutablePath);
            Assert.Equal(LlamaRuntimeCatalog.ReleaseTag, persisted.Manifest.EngineVersion);
        }
        else
        {
            Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(paths.ManifestPath));
            Assert.Equal(oldExecutable, persisted.ExecutablePath);
            Assert.Null(context.LocalAiUpgradeOriginalInstall);
            if (newExecutable is not null)
                Assert.False(File.Exists(newExecutable));

            LocalAiReconcileResult retry = await reconciler.ReconcileAsync(
                temp.Path, plan, "GPU-0", CancellationToken.None);
            Assert.False(retry.Reused);
            Assert.Null(retry.RuntimeInstall);
            Assert.Equal(cacheRoot, retry.ModelInstall?.CacheRoot);
        }
    }

    [Fact]
    public async Task Reconciler_RejectsMigrationCacheRootInsideManagedInstallTree()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        var paths = new LocalAiPaths(temp.Path);
        string cacheRoot = Path.Combine(paths.RootDirectory, "shared-hf-cache");
        using var environment = new EnvironmentScope("HF_HUB_CACHE", cacheRoot);
        var store = new LocalAiManifestStore(paths);
        await store.SaveAsync(CreateManifest(temp.Path, plan, gpuId));
        byte[] original = await File.ReadAllBytesAsync(paths.ManifestPath);
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new AcceptingModelVerifier());

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            reconciler.ReconcileAsync(
                temp.Path,
                plan,
                gpuId,
                CancellationToken.None));

        Assert.Contains("must be outside", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(paths.ManifestPath));
        Assert.False(Directory.Exists(cacheRoot));
    }

    [Fact]
    public async Task Reconciler_MigratesLegacyCudaPrefixedUuidSelector()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        const string gpuUuid = "GPU-cc66bca6-b5ff-dd70-995c-d81a07add980";
        var paths = new LocalAiPaths(temp.Path);
        var store = new LocalAiManifestStore(paths);
        var receipt = CreateManifest(temp.Path, plan, $"cuda:{gpuUuid}");
        await store.SaveAsync(receipt);
        var repair = RepairContext(temp.Path, receipt);
        var preflight = await new PreflightLocalAiHardwareStep(new FixedProbe(RepairHardware("x64", 48, gpuUuid)))
            .ExecuteAsync(repair, CancellationToken.None);
        Assert.Equal(StepOutcome.Success, preflight.Outcome);
        Assert.Equal(gpuUuid, repair.LocalAiEligibility?.SelectedGpu?.StableId);
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new AcceptingModelVerifier());

        LocalAiReconcileResult result = await reconciler.ReconcileAsync(
            temp.Path,
            plan,
            gpuUuid,
            CancellationToken.None);

        LocalAiResolvedInstall migrated = Assert.IsType<LocalAiResolvedInstall>(
            await store.LoadAsync());
        Assert.True(result.Reused);
        Assert.Equal(gpuUuid, result.ResolvedInstall?.Manifest.SelectedGpuId);
        Assert.Equal(gpuUuid, migrated.Manifest.SelectedGpuId);
        Assert.Equal(
            gpuUuid,
            LlamaServerRouterConfiguration.Build(paths, migrated)
                .Environment["CUDA_VISIBLE_DEVICES"]);
    }

    [Fact]
    public async Task Reconciler_RejectsDifferentGpuWithoutDeletingManifest()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        var paths = new LocalAiPaths(temp.Path);
        await new LocalAiManifestStore(paths).SaveAsync(CreateManifest(temp.Path, plan, "GPU-0"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LocalAiInstallReconciler(new ValidRuntimeInspector(), new AcceptingModelVerifier())
                .ReconcileAsync(temp.Path, plan, "GPU-1", CancellationToken.None));

        Assert.True(File.Exists(paths.ManifestPath));
    }

    [Fact]
    public async Task Reconciler_RecoveryRetainsReceiptWhileMissingModelIsRepaired()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        var paths = new LocalAiPaths(temp.Path);
        var store = new LocalAiManifestStore(paths);
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, gpuId);
        await store.SaveAsync(manifest);
        var reconciler = new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new LocalAiModelFileVerifier());

        LocalAiReconcileResult result = await reconciler.ReconcileAsync(
            temp.Path,
            plan,
            gpuId,
            CancellationToken.None,
            allowIncompleteInstallation: true);

        Assert.False(result.Reused);
        Assert.NotNull(result.OriginalInstall);
        Assert.Equal(manifest.Endpoint, result.OriginalInstall!.Manifest.Endpoint);
        Assert.NotNull(result.RuntimeInstall);
        Assert.Null(result.ModelInstall);
        Assert.True(File.Exists(paths.ManifestPath));
    }

    [Fact]
    public async Task ReconcileStep_RecoveryPinsIncompleteReceiptAsRollbackBaseline()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, gpuId);
        await new LocalAiManifestStore(new LocalAiPaths(temp.Path)).SaveAsync(manifest);
        var context = CreateContext(temp.Path, confirmDestructive: false);
        context.Config.LocalAi.Enabled = true;
        context.Config.LocalAiRecoveryGatewayId = "gateway-id";
        context.LocalAiEligibility = new LocalInferenceEligibilityResult(
            LocalInferenceEligibilityStatus.Eligible,
            LocalInferenceEligibilityFailureCode.None,
            LocalInferenceSelectionFailureCode.None,
            plan,
            new GpuInfo(GpuVendor.Nvidia, "Test GPU", StableId: gpuId),
            RequiredTotalMemoryBytes: 0,
            DetectedTotalMemoryBytes: 0,
            RequiredFreeMemoryBytes: 0,
            AvailableFreeMemoryBytes: 0);
        var step = new ReconcileLocalAiInstallationStep(new LocalAiInstallReconciler(
            new ValidRuntimeInspector(),
            new RejectingModelVerifier()));

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Skipped, result.Outcome);
        Assert.Equal(manifest.Endpoint, context.LocalAiRecoveryOriginalInstall?.Manifest.Endpoint);
        Assert.True(context.LocalAiRecoveryReceiptRollbackAllowed);
        Assert.NotNull(context.LocalAiRuntimeInstall);
        Assert.Null(context.LocalAiModelInstall);
    }

    [Fact]
    public async Task RecoveryPipeline_RewritesIncompleteReceiptAfterModelRepair()
    {
        using var temp = new TempDirectory();
        LocalInferencePlan plan = CatalogPlan();
        const string gpuId = "GPU-0";
        LocalAiInstallManifest manifest = CreateManifest(temp.Path, plan, gpuId) with
        {
            RequestedPort = 18803,
            GatewayFallbackModel = "openai/gpt-5",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(manifest);
        LocalAiResolvedInstall original = (await store.LoadAsync())!;
        var context = CreateContext(temp.Path, confirmDestructive: false);
        context.Config.LocalAi.Enabled = true;
        context.Config.LocalAiRecoveryGatewayId = "gateway-id";
        context.LocalAiPort = manifest.RequestedPort;
        context.LocalAiEligibility = new LocalInferenceEligibilityResult(
            LocalInferenceEligibilityStatus.Eligible,
            LocalInferenceEligibilityFailureCode.None,
            LocalInferenceSelectionFailureCode.None,
            plan,
            new GpuInfo(GpuVendor.Nvidia, "Test GPU", StableId: gpuId),
            RequiredTotalMemoryBytes: 0,
            DetectedTotalMemoryBytes: 0,
            RequiredFreeMemoryBytes: 0,
            AvailableFreeMemoryBytes: 0);
        var pipeline = new SetupPipeline(
        [
            new ReconcileLocalAiInstallationStep(new LocalAiInstallReconciler(
                new ValidRuntimeInspector(),
                new RejectingModelVerifier())),
            new CompleteModelRepairStep(temp.Path, plan),
            new PersistLocalAiManifestStep(),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.Equal(PipelineOutcome.Success, result.Outcome);
        LocalAiResolvedInstall repaired = (await store.LoadAsync())!;
        Assert.Null(repaired.Endpoint);
        Assert.Equal(manifest.RequestedPort, repaired.Manifest.RequestedPort);
        Assert.Equal(manifest.GatewayFallbackModel, repaired.Manifest.GatewayFallbackModel);
        Assert.Equal(manifest.InstalledAtUtc, repaired.Manifest.InstalledAtUtc);
        Assert.Equal(LocalAiInstallManifest.HubCacheReceiptSchemaVersion, repaired.Manifest.SchemaVersion);
        Assert.Equal(CacheRoot(temp.Path), repaired.Manifest.ModelCacheRoot);
        Assert.Equal(repaired.Manifest.CachedModelPath, repaired.ModelPath);
        Assert.False(context.LocalAiManifestCreatedThisRun);
    }

    [Theory]
    [InlineData(1L << 20)]
    [InlineData((2L << 30) - 1)]
    [InlineData(null)]
    public async Task RuntimeRepair_InsufficientOrUnknownSpaceStopsBeforeCleanupOrDownload(long? availableBytes)
    {
        using var temp = new TempDirectory();
        using var environment = new EnvironmentScope("HF_HUB_CACHE", CacheRoot(temp.Path));
        var paths = new LocalAiPaths(temp.Path);
        var plan = CatalogPlan();
        var receipt = CreateRetiredManifest(temp.Path, plan, "GPU-0");
        await new LocalAiManifestStore(paths).SaveAsync(receipt);
        var original = await File.ReadAllBytesAsync(paths.ManifestPath);
        var context = CreateContext(temp.Path, confirmDestructive: false);
        context.Config.LocalAi.Enabled = true;
        context.Config.LocalAi.SelectedModelId = receipt.ModelCatalogId;
        context.Config.LocalAi.InstalledReceiptModelId = receipt.ModelCatalogId;
        // Even a healthy preflight snapshot cannot authorize a later write on a full drive.
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 96L << 30, CudaMajorVersion: 13, StableId: "GPU-0")],
            false, new(100L << 30, 100L << 30, SharesVolume: false));
        var preflight = new PreflightLocalAiHardwareStep(new RepairProbe(hardware));
        Assert.Equal(StepOutcome.Success, (await preflight.ExecuteAsync(context, CancellationToken.None)).Outcome);
        var reconcile = new ReconcileLocalAiInstallationStep(new LocalAiInstallReconciler(
            new ValidRuntimeInspector(), new AcceptingModelVerifier()));
        Assert.Equal(StepOutcome.Skipped, (await reconcile.ExecuteAsync(context, CancellationToken.None)).Outcome);
        Assert.Null(context.LocalAiRuntimeInstall);
        Assert.NotNull(context.LocalAiModelInstall);

        string target = Path.GetDirectoryName(paths.ResolveContainedPath(
            CreateManifest(temp.Path, plan, "GPU-0").ExecutablePath, "runtime"))!;
        Directory.CreateDirectory(target);
        string marker = Path.Combine(target, "existing.txt");
        await File.WriteAllTextAsync(marker, "untouched");
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        var step = new AcquireLocalAiRuntimeStep(new LlamaRuntimeInstaller(client), directory =>
        {
            Assert.Equal(paths.RootDirectory, directory);
            return availableBytes ?? throw new IOException("Runtime volume unavailable.");
        });
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(0, requests);
        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Contains(availableBytes.HasValue ? "2 GiB" : "Could not check free space", result.Message);
        Assert.Equal("untouched", await File.ReadAllTextAsync(marker));
        Assert.Equal(original, await File.ReadAllBytesAsync(paths.ManifestPath));
    }

    private sealed class RepairProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    [Fact]
    public async Task RuntimeRepair_ReusesCachedArchivesAtReserveAndSkipsCheckForVerifiedRuntime()
    {
        using var temp = new TempDirectory();
        using var environment = new EnvironmentScope("HF_HUB_CACHE", CacheRoot(temp.Path));
        var set = CreateCacheTestSet("repair");
        var plan = CatalogPlan() with { Runtime = set.Runtime };
        var paths = new LocalAiPaths(temp.Path);
        var context = CreateContext(temp.Path, confirmDestructive: false);
        context.Config.LocalAi.Enabled = true;
        context.LocalAiEligibility = new(LocalInferenceEligibilityStatus.Eligible,
            LocalInferenceEligibilityFailureCode.None, LocalInferenceSelectionFailureCode.None,
            plan, new GpuInfo(GpuVendor.Nvidia, "Test GPU", StableId: "GPU-0"), 0, 0, 0, 0);
        using var firstClient = new HttpClient(new DelegateHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? set.Binary : set.Dependency),
        }));
        var fresh = new AcquireLocalAiRuntimeStep(new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(firstClient, archiveCacheEnabled: true), new ValidRuntimeInspector()),
            _ => throw new InvalidOperationException("Fresh installs use preflight disk admission."));
        Assert.Equal(StepOutcome.Success, (await fresh.ExecuteAsync(context, CancellationToken.None)).Outcome);

        await new LocalAiManifestStore(paths).SaveAsync(CreateManifest(temp.Path, plan, "GPU-0"));
        using var client = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("Verified runtime archives must not be downloaded.")));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client, archiveCacheEnabled: true), new ValidRuntimeInspector());
        string? checkedDirectory = null;
        var acquire = new AcquireLocalAiRuntimeStep(installer, directory =>
        {
            checkedDirectory = directory;
            return 2L << 30;
        });
        var reconcile = new ReconcileLocalAiInstallationStep(new LocalAiInstallReconciler(
            new InvalidRuntimeInspector(), new AcceptingModelVerifier()));
        Assert.Equal(StepOutcome.Skipped, (await reconcile.ExecuteAsync(context, CancellationToken.None)).Outcome);
        Assert.NotNull(context.LocalAiModelInstall);
        Assert.Null(context.LocalAiRuntimeInstall);
        Assert.Equal(StepOutcome.Success, (await acquire.ExecuteAsync(context, CancellationToken.None)).Outcome);
        Assert.Equal(paths.RootDirectory, checkedDirectory);
        Assert.Equal(2, context.LocalAiRuntimeInstall!.ReusedCachedArchiveCount);

        var reuse = new ReconcileLocalAiInstallationStep(new LocalAiInstallReconciler(
            new ValidRuntimeInspector(), new AcceptingModelVerifier()));
        Assert.Equal(StepOutcome.Success, (await reuse.ExecuteAsync(context, CancellationToken.None)).Outcome);
        var noAcquisition = new AcquireLocalAiRuntimeStep(installer,
            _ => throw new InvalidOperationException("Runtime reuse needs no disk admission."));
        Assert.Equal(StepOutcome.Skipped, (await noAcquisition.ExecuteAsync(context, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task RuntimeInstall_ReusesVerifiedCacheAfterLocalAiRootRemoval()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        int requests = 0;
        using var firstClient = new HttpClient(new DelegateHandler(request =>
        {
            requests++;
            byte[] bytes = request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? binaryZip
                : dependencyZip;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var firstInstaller = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(firstClient, archiveCacheEnabled: true),
            new ValidRuntimeInspector());

        LlamaRuntimeInstallResult first = await firstInstaller.InstallAsync(
            temp.Path,
            runtime,
            progress: null,
            CancellationToken.None);

        Assert.Equal(2, requests);
        Assert.Equal(0, first.ReusedCachedArchiveCount);
        string cacheRoot = Path.Combine(temp.Path, "LocalAICache", "archives");
        string cachedBinary = Path.Combine(cacheRoot, Sha256(binaryZip), "runtime.zip");
        string cachedDependency = Path.Combine(cacheRoot, Sha256(dependencyZip), "dependency.zip");
        Assert.Equal(binaryZip, await File.ReadAllBytesAsync(cachedBinary));
        Assert.Equal(dependencyZip, await File.ReadAllBytesAsync(cachedDependency));

        Assert.True(LocalAiPathPolicy.TryDeleteManagedTree(
            temp.Path,
            new LocalAiPaths(temp.Path).RootDirectory,
            allowRoot: true,
            out string deleteError), deleteError);
        Assert.False(Directory.Exists(new LocalAiPaths(temp.Path).RootDirectory));

        using var secondClient = new HttpClient(new DelegateHandler(_ =>
            throw new InvalidOperationException("HTTP must not run for cached runtime archives.")));
        var secondInstaller = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(secondClient, archiveCacheEnabled: true),
            new ValidRuntimeInspector());

        LlamaRuntimeInstallResult second = await secondInstaller.InstallAsync(
            temp.Path,
            runtime,
            progress: null,
            CancellationToken.None);

        Assert.True(second.CreatedThisRun);
        Assert.Equal(2, second.ReusedCachedArchiveCount);
        Assert.Equal(2, requests);
        Assert.True(File.Exists(Path.Combine(second.InstallDirectory, "llama-server.exe")));
    }

    [Fact]
    public async Task RuntimeInstall_ReplacesCorruptCachedArchive()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        string cacheRoot = Path.Combine(temp.Path, "LocalAICache", "archives");
        string cachedBinary = Path.Combine(cacheRoot, Sha256(binaryZip), "runtime.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedBinary)!);
        byte[] corrupt = new byte[binaryZip.Length];
        new Random(1234).NextBytes(corrupt);
        await File.WriteAllBytesAsync(cachedBinary, corrupt);
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            requests++;
            byte[] bytes = request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? binaryZip
                : dependencyZip;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client, archiveCacheEnabled: true),
            new ValidRuntimeInspector());

        LlamaRuntimeInstallResult result = await installer.InstallAsync(
            temp.Path,
            runtime,
            progress: null,
            CancellationToken.None);

        Assert.Equal(2, requests);
        Assert.Equal(0, result.ReusedCachedArchiveCount);
        Assert.Equal(binaryZip, await File.ReadAllBytesAsync(cachedBinary));
    }

    [Fact]
    public async Task RuntimeInstall_DoesNotWriteThroughJunctionedCacheRoot()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        string cacheRoot = Path.Combine(temp.Path, "LocalAICache");
        CreateJunction(cacheRoot, outside.Path);
        int requests = 0;
        try
        {
            using var client = new HttpClient(new DelegateHandler(request =>
            {
                requests++;
                byte[] bytes = request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                    ? binaryZip
                    : dependencyZip;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }));
            var installer = new LlamaRuntimeInstaller(
                new LocalAiArtifactInstaller(client, archiveCacheEnabled: true),
                new ValidRuntimeInspector());

            LlamaRuntimeInstallResult result = await installer.InstallAsync(
                temp.Path,
                runtime,
                progress: null,
                CancellationToken.None);

            Assert.True(result.CreatedThisRun);
            Assert.Equal(0, result.ReusedCachedArchiveCount);
            Assert.True(File.Exists(Path.Combine(result.InstallDirectory, "llama-server.exe")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside.Path));
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
                Directory.Delete(cacheRoot);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(LocalAiArtifactInstaller.DefaultRetainedStaleArchiveSets)]
    public async Task RuntimeInstall_PrunesCacheToNewestCompleteSets(int retainedSets)
    {
        using var temp = new TempDirectory();
        string unrelated = Directory.CreateDirectory(Path.Combine(ArchivesRoot(temp.Path), "not-a-hash")).FullName;
        CacheTestSet[] history = Enumerable.Range(1, 5).Select(index => CreateCacheTestSet($"old-{index}")).ToArray();
        CacheTestSet current = CreateCacheTestSet("current");

        foreach (CacheTestSet set in history.Append(current))
            await InstallCacheTestSetAsync(temp.Path, set, retainedSets);

        Assert.True(IsWhollyCached(temp.Path, current));
        for (int index = 0; index < history.Length; index++)
        {
            bool kept = index >= history.Length - retainedSets;
            Assert.Equal(kept, IsWhollyCached(temp.Path, history[index]));
            Assert.Equal(kept, IsPartlyCached(temp.Path, history[index]));
        }
        Assert.True(Directory.Exists(unrelated));
    }

    [Fact]
    public async Task RuntimeInstall_FailedAcquisitionDoesNotDisplaceCompleteSet()
    {
        using var temp = new TempDirectory();
        CacheTestSet complete = CreateCacheTestSet("complete");
        CacheTestSet failed = CreateCacheTestSet("failed");
        CacheTestSet next = CreateCacheTestSet("next");
        await InstallCacheTestSetAsync(temp.Path, complete, retainedSets: 1);

        await Assert.ThrowsAsync<LocalAiArtifactInstallException>(() => InstallCacheTestSetAsync(
            temp.Path,
            failed,
            retainedSets: 1,
            failDependencyDownload: true));

        Assert.True(IsCached(temp.Path, failed.Binary));
        Assert.True(IsWhollyCached(temp.Path, complete));

        await InstallCacheTestSetAsync(temp.Path, next, retainedSets: 1);

        Assert.True(IsWhollyCached(temp.Path, next));
        Assert.True(IsWhollyCached(temp.Path, complete));
        Assert.False(IsPartlyCached(temp.Path, failed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeInstall_RejectedOrCancelledInspectionLeavesCacheUnchanged(bool cancel)
    {
        using var temp = new TempDirectory();
        CacheTestSet baseline = CreateCacheTestSet("baseline");
        CacheTestSet rejected = CreateCacheTestSet("rejected");
        await InstallCacheTestSetAsync(temp.Path, baseline, retainedSets: 0);
        Dictionary<string, (byte[] Bytes, DateTime LastWriteUtc)> before = SnapshotCache(temp.Path);
        using var cancellation = new CancellationTokenSource();
        ILlamaRuntimeInspector inspector = cancel
            ? new CancellingRuntimeInspector(cancellation)
            : new InvalidRuntimeInspector();

        Exception? error = await Record.ExceptionAsync(() => InstallCacheTestSetAsync(
            temp.Path,
            rejected,
            retainedSets: 0,
            inspector: inspector,
            cancellationToken: cancellation.Token));

        Assert.IsAssignableFrom(cancel ? typeof(OperationCanceledException) : typeof(LocalAiArtifactInstallException), error);
        Dictionary<string, (byte[] Bytes, DateTime LastWriteUtc)> after = SnapshotCache(temp.Path);
        Assert.All(before, entry =>
        {
            Assert.True(after.TryGetValue(entry.Key, out var observed), entry.Key);
            Assert.Equal(entry.Value.Bytes, observed.Bytes);
            Assert.Equal(entry.Value.LastWriteUtc, observed.LastWriteUtc);
        });
        Assert.True(IsWhollyCached(temp.Path, rejected));
        Assert.True(LocalAiPathPolicy.TryResolve(
            temp.Path,
            LlamaRuntimeInstaller.Component(rejected.Runtime),
            out LocalAiSetupPaths paths,
            out string pathError), pathError);
        Assert.False(Directory.Exists(paths.InstallDirectory));
    }

    [Fact]
    public async Task RuntimeInstall_KeepsArchiveSharedWithRetainedSet()
    {
        using var temp = new TempDirectory();
        byte[] sharedDependency = CreateZip(("cudart64_13.dll", "shared"u8.ToArray()));
        CacheTestSet oldest = CreateCacheTestSet("oldest", sharedDependency);
        CacheTestSet retained = CreateCacheTestSet("retained", sharedDependency);
        CacheTestSet current = CreateCacheTestSet("current");

        foreach (CacheTestSet set in new[] { oldest, retained, current })
            await InstallCacheTestSetAsync(temp.Path, set, retainedSets: 1);

        Assert.False(IsCached(temp.Path, oldest.Binary));
        Assert.True(IsWhollyCached(temp.Path, retained));
        Assert.True(IsWhollyCached(temp.Path, current));
    }

    [Fact]
    public async Task RuntimeInstall_UnusableSetRecordsNeitherCountNorFail()
    {
        using var temp = new TempDirectory();
        CacheTestSet complete = CreateCacheTestSet("complete");
        CacheTestSet current = CreateCacheTestSet("current");
        await InstallCacheTestSetAsync(temp.Path, complete, retainedSets: 1);
        string setsRoot = Path.Combine(temp.Path, "LocalAICache", "sets");
        string malformed = Path.Combine(setsRoot, new string('d', 64) + ".json");
        await File.WriteAllTextAsync(malformed, "{ not json");
        LocalAiArchiveCacheRetention.SetMember[] missingMembers = [new(new string('e', 64), "gone.zip")];
        string missing = Path.Combine(setsRoot, LocalAiArchiveCacheRetention.SetId(missingMembers) + ".json");
        await File.WriteAllTextAsync(missing, System.Text.Json.JsonSerializer.Serialize(
            new LocalAiArchiveCacheRetention.SetRecord(
                LocalAiArchiveCacheRetention.SetRecordSchemaVersion,
                missingMembers,
                DateTimeOffset.UtcNow.AddYears(1))));

        await InstallCacheTestSetAsync(temp.Path, current, retainedSets: 1);

        Assert.True(IsWhollyCached(temp.Path, complete));
        Assert.True(IsWhollyCached(temp.Path, current));
        Assert.False(File.Exists(malformed));
        Assert.False(File.Exists(missing));
    }

    private sealed record CacheTestSet(LlamaRuntimeVariant Runtime, byte[] Binary, byte[] Dependency);

    /// <summary>Creates a two-archive runtime set whose pins are unique to <paramref name="tag"/>.</summary>
    private static CacheTestSet CreateCacheTestSet(string tag, byte[]? dependency = null)
    {
        byte[] binary = CreateZip(("llama-server.exe", System.Text.Encoding.UTF8.GetBytes($"server-{tag}")));
        dependency ??= CreateZip(("cudart64_13.dll", System.Text.Encoding.UTF8.GetBytes($"cuda-{tag}")));
        return new(CreateRuntime(binary, dependency), binary, dependency);
    }

    private static async Task InstallCacheTestSetAsync(
        string localDataDirectory,
        CacheTestSet set,
        int retainedSets,
        bool failDependencyDownload = false,
        ILlamaRuntimeInspector? inspector = null,
        CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(new DelegateHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(set.Binary) }
                : failDependencyDownload
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(set.Dependency) }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client, archiveCacheEnabled: true, retainedSets),
            inspector ?? new ValidRuntimeInspector());

        await installer.InstallAsync(localDataDirectory, set.Runtime, progress: null, cancellationToken);
    }

    private static string ArchivesRoot(string localDataDirectory) =>
        Path.Combine(localDataDirectory, "LocalAICache", "archives");

    private static bool IsCached(string localDataDirectory, byte[] archive) =>
        Directory.Exists(Path.Combine(ArchivesRoot(localDataDirectory), Sha256(archive)));

    private static bool IsWhollyCached(string localDataDirectory, CacheTestSet set) =>
        IsCached(localDataDirectory, set.Binary) && IsCached(localDataDirectory, set.Dependency);

    private static bool IsPartlyCached(string localDataDirectory, CacheTestSet set) =>
        IsCached(localDataDirectory, set.Binary) || IsCached(localDataDirectory, set.Dependency);

    private static Dictionary<string, (byte[] Bytes, DateTime LastWriteUtc)> SnapshotCache(string localDataDirectory) =>
        Directory.EnumerateFiles(Path.Combine(localDataDirectory, "LocalAICache"), "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path)));

    [Fact]
    public async Task RuntimeInstall_DisabledCacheNeitherReadsWritesNorPrunes()
    {
        using var temp = new TempDirectory();
        byte[] binaryZip = CreateZip(("llama-server.exe", "server"u8.ToArray()));
        byte[] dependencyZip = CreateZip(("cudart64_13.dll", "cuda"u8.ToArray()));
        LlamaRuntimeVariant runtime = CreateRuntime(binaryZip, dependencyZip);
        string archivesRoot = Path.Combine(temp.Path, "LocalAICache", "archives");
        string cachedBinary = Path.Combine(archivesRoot, Sha256(binaryZip), "runtime.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedBinary)!);
        await File.WriteAllBytesAsync(cachedBinary, binaryZip);
        string[] stale = Enumerable.Range(1, 5)
            .Select(index => Directory.CreateDirectory(
                Path.Combine(archivesRoot, new string((char)('0' + index), 64))).FullName)
            .ToArray();
        int requests = 0;
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            requests++;
            byte[] bytes = request.RequestUri!.AbsolutePath.EndsWith("runtime.zip", StringComparison.Ordinal)
                ? binaryZip
                : dependencyZip;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var installer = new LlamaRuntimeInstaller(
            new LocalAiArtifactInstaller(client, archiveCacheEnabled: false),
            new ValidRuntimeInspector());

        LlamaRuntimeInstallResult result = await installer.InstallAsync(
            temp.Path,
            runtime,
            progress: null,
            CancellationToken.None);

        Assert.Equal(2, requests);
        Assert.Equal(0, result.ReusedCachedArchiveCount);
        Assert.False(Directory.Exists(Path.Combine(archivesRoot, Sha256(dependencyZip))));
        Assert.All(stale, entry => Assert.True(Directory.Exists(entry)));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("yes", true)]
    public void ArchiveCacheDisableVariable_ParsesSetValues(string? value, bool disabled)
    {
        Assert.Equal(disabled, LocalAiArtifactInstaller.IsArchiveCacheDisabled(value));
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData("", 3)]
    [InlineData(" ", 3)]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData(" 5 ", 5)]
    [InlineData("-1", 3)]
    [InlineData("two", 3)]
    [InlineData("1.5", 3)]
    public void ArchiveCacheRetainedSetsVariable_ParsesSetValues(string? value, int expected)
    {
        Assert.Equal(expected, LocalAiArtifactInstaller.ParseRetainedArchiveSets(value));
    }

    [Fact]
    public async Task FreshProcessUninstall_RemovesCanonicalLocalAiRoot()
    {
        using var temp = new TempDirectory();
        string root = new LocalAiPaths(temp.Path).RootDirectory;
        string sharedCacheModel = Path.Combine(temp.Path, "hf-cache", "models--owner--repo", "snapshots", new string('a', 40), "model.gguf");
        string cachedArchive = Path.Combine(temp.Path, "LocalAICache", "archives", new string('a', 64), "runtime.zip");
        Directory.CreateDirectory(Path.Combine(root, "engines", "runtime"));
        Directory.CreateDirectory(Path.GetDirectoryName(sharedCacheModel)!);
        Directory.CreateDirectory(Path.GetDirectoryName(cachedArchive)!);
        await File.WriteAllTextAsync(Path.Combine(root, "state.json"), "corrupt but app-owned");
        await File.WriteAllTextAsync(Path.Combine(root, "engines", "runtime", "file.bin"), "data");
        await File.WriteAllTextAsync(sharedCacheModel, "shared");
        await File.WriteAllTextAsync(cachedArchive, "cached");
        SetupContext context = CreateContext(temp.Path, confirmDestructive: true);
        var messages = new List<string>();
        context.Logger.LogEmitted += (_, entry) => messages.Add(entry.Message);

        PipelineResult result = await new SetupPipeline([new PersistLocalAiManifestStep()])
            .UninstallAsync(context);

        Assert.Equal(PipelineOutcome.Success, result.Outcome);
        Assert.False(Directory.Exists(root));
        Assert.Equal("shared", await File.ReadAllTextAsync(sharedCacheModel));
        Assert.Equal("cached", await File.ReadAllTextAsync(cachedArchive));
        // The logger redacts 43-character identifiers as tokens, so the variable
        // name must stay readable in the sanitized uninstall message.
        string cacheMessage = Assert.Single(messages, message => message.StartsWith("Kept the verified", StringComparison.Ordinal));
        Assert.Contains(LocalAiArtifactInstaller.RetainedArchiveSetsEnvironmentVariable, cacheMessage);
        Assert.Contains("LocalAICache", cacheMessage);
    }

    [Fact]
    public async Task FreshProcessUninstall_RejectsDescendantJunctionBeforeDeletingAnything()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        string root = new LocalAiPaths(temp.Path).RootDirectory;
        Directory.CreateDirectory(root);
        string retained = Path.Combine(root, "retained.txt");
        string outsideFile = Path.Combine(outside.Path, "outside.txt");
        await File.WriteAllTextAsync(retained, "retain");
        await File.WriteAllTextAsync(outsideFile, "outside");
        string junction = Path.Combine(root, "linked");
        CreateJunction(junction, outside.Path);
        try
        {
            PipelineResult result = await new SetupPipeline([new PersistLocalAiManifestStep()])
                .UninstallAsync(CreateContext(temp.Path, confirmDestructive: true));

            Assert.Equal(PipelineOutcome.Failed, result.Outcome);
            Assert.True(File.Exists(retained));
            Assert.True(File.Exists(outsideFile));
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction);
        }
    }

    [Fact]
    public async Task NormalRollback_DoesNotRemoveExistingLocalAiRoot()
    {
        using var temp = new TempDirectory();
        string root = new LocalAiPaths(temp.Path).RootDirectory;
        Directory.CreateDirectory(root);
        string retained = Path.Combine(root, "retained.txt");
        await File.WriteAllTextAsync(retained, "retain");
        SetupContext context = CreateContext(temp.Path, confirmDestructive: false);

        await new PersistLocalAiManifestStep().RollbackAsync(context, CancellationToken.None);

        Assert.True(File.Exists(retained));
    }

    private static SetupContext CreateContext(string localDataDirectory, bool confirmDestructive)
    {
        var config = new SetupConfig { ConfirmDestructive = confirmDestructive };
        var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        return new SetupContext(
            config,
            logger,
            new TransactionJournal(filePath: null),
            new CommandRunner(logger),
            CancellationToken.None,
            dataDir: Path.Combine(localDataDirectory, "roaming"),
            localDataDir: localDataDirectory);
    }

    // A single-file model keeps these receipts free of additional assets.
    private static LocalInferencePlan CatalogPlan()
    {
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(
            System.Runtime.InteropServices.Architecture.X64)!;
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen38_27BModelId)!;
        return new LocalInferencePlan(
            runtime,
            model,
            LocalModelCatalog.GetProfiles(model)[0],
            LocalInferenceModelSelectionOrigin.Default);
    }

    private static LocalAiInstallManifest CreateManifest(
        string localDataDirectory,
        LocalInferencePlan plan,
        string gpuId)
    {
        LocalAiComponentIdentity component = LlamaRuntimeInstaller.Component(plan.Runtime);
        Assert.True(LocalAiPathPolicy.TryResolve(
            localDataDirectory,
            component,
            out LocalAiSetupPaths setupPaths,
            out string error), error);
        var paths = new LocalAiPaths(localDataDirectory);
        var source = Assert.IsType<HuggingFaceRevisionSource>(plan.Model.Weights.Source);
        Assert.True(LocalAiPathPolicy.TryGetModelPaths(
            setupPaths,
            source.RepositoryId,
            source.RevisionSha,
            plan.Model.Weights.RelativePath,
            out string modelPath,
            out _,
            out error), error);
        string executable = Path.Combine(setupPaths.InstallDirectory, LlamaRuntimeCatalog.ServerExecutableName);
        return new LocalAiInstallManifest
        {
            EngineVersion = LlamaRuntimeCatalog.ReleaseTag,
            Architecture = "x64",
            RuntimeId = plan.Runtime.Id,
            ModelCatalogId = plan.Model.Id,
            SelectedGpuId = gpuId,
            ExecutablePath = Path.GetRelativePath(paths.RootDirectory, executable),
            RuntimeAssets = plan.Runtime.Artifacts.Select(artifact => new LocalAiAssetReceipt
            {
                FileName = Path.GetFileName(artifact.RelativePath),
                SourceUrl = artifact.DownloadUri.AbsoluteUri,
                SizeBytes = artifact.SizeBytes,
                Sha256 = artifact.Sha256.Value,
            }).ToImmutableArray(),
            ModelPath = Path.GetRelativePath(paths.RootDirectory, modelPath),
            ModelId = $"{source.RepositoryId}@{source.RevisionSha}",
            ModelAlias = plan.Model.Id,
            ModelAsset = new LocalAiAssetReceipt
            {
                FileName = Path.GetFileName(plan.Model.Weights.RelativePath),
                SourceUrl = plan.Model.Weights.DownloadUri.AbsoluteUri,
                SizeBytes = plan.Model.Weights.SizeBytes,
                Sha256 = plan.Model.Weights.Sha256.Value,
            },
            Endpoint = "http://127.0.0.1:18803/v1",
            ContextLength = plan.Profile.ContextTokens,
            KeyCachePrecision = plan.Profile.KeyCachePrecision,
            ValueCachePrecision = plan.Profile.ValueCachePrecision,
            DraftKeyCachePrecision = plan.Profile.DraftKeyCachePrecision,
            DraftValueCachePrecision = plan.Profile.DraftValueCachePrecision,
        };
    }

    private static LocalAiInstallManifest CreateRetiredManifest(
        string localDataDirectory,
        LocalInferencePlan plan,
        string gpuId)
    {
        LlamaRuntimeVariant retired = LlamaRuntimeCatalog.FindInstalled("b10655-cuda13-x64")!;
        return CreateManifest(localDataDirectory, plan, gpuId) with
        {
            EngineVersion = "b10655",
            RuntimeId = retired.Id,
            // Use the shipped path, not the installer helper under test.
            ExecutablePath = Path.Combine("engines", "llama-server", "b10655", "win-x64", "llama-server.exe"),
            RuntimeAssets = retired.Artifacts.Select(artifact => new LocalAiAssetReceipt
            {
                FileName = Path.GetFileName(artifact.RelativePath),
                SourceUrl = artifact.DownloadUri.AbsoluteUri,
                SizeBytes = artifact.SizeBytes,
                Sha256 = artifact.Sha256.Value,
            }).ToImmutableArray(),
        };
    }

    private sealed class LengthlessHttpsEndpoint : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;
        private readonly byte[] _body;

        private LengthlessHttpsEndpoint(TcpListener listener, X509Certificate2 certificate, byte[] body)
        {
            _listener = listener;
            _certificate = certificate;
            _body = body;
            _accept = AcceptAsync();
        }

        public string RequestText { get; private set; } = "";

        public string ResponseHead { get; private set; } = "";

        public static async Task<LengthlessHttpsEndpoint> StartAsync(byte[] body)
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=huggingface.co",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("huggingface.co");
            request.CertificateExtensions.Add(names.Build());
            using X509Certificate2 ephemeral = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(2));
            X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(
                ephemeral.Export(X509ContentType.Pfx),
                password: null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = new LengthlessHttpsEndpoint(listener, certificate, body);
            await Task.Yield();
            return endpoint;
        }

        public HttpClient CreateClient()
        {
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            string thumbprint = _certificate.Thumbprint;
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cancellationToken)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is X509Certificate2 presented &&
                string.Equals(presented.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase);
            return new HttpClient(handler)
            {
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _accept.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                using RSA? key = _certificate.GetRSAPrivateKey();
                if (key is RSACng cng)
                    cng.Key.Delete();
                _certificate.Dispose();
                _stop.Dispose();
            }
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                using (client)
                await using (var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
                {
                    await ssl.AuthenticateAsServerAsync(_certificate).ConfigureAwait(false);
                    using var reader = new StreamReader(ssl, leaveOpen: true);
                    var head = new StringBuilder();
                    while (true)
                    {
                        string? line = await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false);
                        if (line is null || line.Length == 0)
                            break;
                        head.AppendLine(line);
                    }

                    RequestText = head.ToString();
                    string chunk = Convert.ToHexString(new byte[] { (byte)_body.Length }).TrimStart('0');
                    if (chunk.Length == 0)
                        chunk = "0";
                    string response =
                        "HTTP/1.1 200 OK\r\n" +
                        "Transfer-Encoding: chunked\r\n" +
                        "Connection: close\r\n" +
                        "\r\n" +
                        chunk + "\r\n";
                    ResponseHead = response[..response.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
                    byte[] prefix = Encoding.ASCII.GetBytes(response);
                    await ssl.WriteAsync(prefix).ConfigureAwait(false);
                    await ssl.WriteAsync(_body).ConfigureAwait(false);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n")).ConfigureAwait(false);
                    await ssl.FlushAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static LocalModelInfo CreateModel(byte[] bytes, string relativePath = "model.gguf")
    {
        var source = new HuggingFaceRevisionSource("owner/repo", new string('a', 40));
        var artifact = new PinnedArtifact(
            "test-model",
            ArtifactRole.ModelWeights,
            source,
            relativePath,
            bytes.Length,
            new Sha256Digest(Sha256(bytes)));
        return new LocalModelInfo(
            "test-model",
            "Test model",
            "Test",
            "Q4",
            artifact,
            new LocalModelRunRecipe(
                128,
                128,
                1,
                1,
                1,
                128,
                true,
                true,
                SpeculativeDecodingMode.DraftMtp,
                1,
                new ModelSamplingPreset(0.6, 20, 0.95, 0, 1, 0)),
            IsDefault: true,
            IsExplicitAlternative: false,
            SupportsVision: false);
    }

    private static LocalModelInfo CreateModelWithDraft(byte[] primaryBytes, PinnedArtifact draftWeights)
    {
        var source = new HuggingFaceRevisionSource("owner/repo", new string('a', 40));
        var artifact = new PinnedArtifact(
            "test-model-dflash",
            ArtifactRole.ModelWeights,
            source,
            "model.gguf",
            primaryBytes.Length,
            new Sha256Digest(Sha256(primaryBytes)));
        return new LocalModelInfo(
            "test-model-dflash",
            "Test model (DFlash)",
            "Test",
            "Q4",
            artifact,
            new LocalModelRunRecipe(
                128,
                128,
                1,
                1,
                1,
                128,
                true,
                true,
                SpeculativeDecodingMode.DraftDFlash,
                1,
                new ModelSamplingPreset(0.6, 20, 0.95, 0, 1, 0),
                draftWeights),
            IsDefault: true,
            IsExplicitAlternative: false,
            SupportsVision: false);
    }

    private static LlamaRuntimeVariant CreateRuntime(byte[] binaryZip, byte[] dependencyZip)
    {
        var source = new GitHubReleaseSource("owner/repo", "v1", new string('b', 40));
        return new LlamaRuntimeVariant(
            "test-runtime",
            Architecture.X64,
            new Version(13, 0),
            [
                new PinnedArtifact(
                    "test-runtime-bin",
                    ArtifactRole.RuntimeBinary,
                    source,
                    "runtime.zip",
                    binaryZip.Length,
                    new Sha256Digest(Sha256(binaryZip))),
                new PinnedArtifact(
                    "test-runtime-dep",
                    ArtifactRole.RuntimeDependency,
                    source,
                    "dependency.zip",
                    dependencyZip.Length,
                    new Sha256Digest(Sha256(dependencyZip))),
            ]);
    }

    private static (string ModelPath, string PartialPath) ResolveModelPaths(
        string localDataDirectory,
        LocalAiComponentIdentity component,
        LocalModelInfo model)
    {
        var source = Assert.IsType<HuggingFaceRevisionSource>(model.Weights.Source);
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
            CacheRoot(localDataDirectory),
            source.RepositoryId,
            source.RevisionSha,
            model.Weights.RelativePath,
            out string modelPath,
            out string partialPath,
            out string error), error);
        return (modelPath, partialPath);
    }

    private static HuggingFaceModelInstaller CreateModelInstaller(
        HttpClient client,
        string localDataDirectory) =>
        new(client, Task.Delay, () => CacheRoot(localDataDirectory));

    private static string CacheRoot(string localDataDirectory) =>
        Path.Combine(localDataDirectory, "hf-cache");

    private static LocalAiComponentIdentity TestComponent() =>
        new("llama-server", "v1", "win-x64");

    private static byte[] CreateZip(params (string Name, byte[] Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream destination = entry.Open();
                destination.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static byte[] CreateZip(params (string Name, byte[] Content, int ExternalAttributes)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content, int externalAttributes) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                entry.ExternalAttributes = externalAttributes;
                using Stream destination = entry.Open();
                destination.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void CreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start mklink.");
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }

    private sealed class AsyncDelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request);
    }

    private sealed class BlockingReadStream(
        byte[] bytes,
        TaskCompletionSource entered,
        TaskCompletionSource release) : MemoryStream(bytes, writable: false)
    {
        private bool _blocked;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!_blocked)
            {
                _blocked = true;
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class EofCallbackStream(byte[] bytes, Action callback)
        : MemoryStream(bytes, writable: false)
    {
        private bool _called;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            InvokeOnEof(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            InvokeOnEof(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            InvokeOnEof(read);
            return read;
        }

        private void InvokeOnEof(int read)
        {
            if (read != 0 || _called)
                return;
            _called = true;
            callback();
        }
    }

    private sealed class ThrowAfterPrefixStream(byte[] bytes, int prefixLength) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= prefixLength)
                throw new IOException("Simulated interrupted response body.");
            int length = Math.Min(Math.Min(count, prefixLength - _position), bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, length);
            _position += length;
            return length;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position >= prefixLength)
                return ValueTask.FromException<int>(new IOException("Simulated interrupted response body."));
            int length = Math.Min(Math.Min(buffer.Length, prefixLength - _position), bytes.Length - _position);
            bytes.AsMemory(_position, length).CopyTo(buffer);
            _position += length;
            return ValueTask.FromResult(length);
        }
    }

    private sealed class ValidRuntimeInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(
            string installDirectory,
            LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken) =>
            Task.FromResult(new LlamaRuntimeInspection(true, null));
    }

    private sealed class InvalidRuntimeInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(
            string installDirectory,
            LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken) =>
            Task.FromResult(new LlamaRuntimeInspection(false, "simulated corrupted runtime"));
    }

    private sealed class VcRuntimeAssertingInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(
            string installDirectory,
            LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken)
        {
            Assert.All(
                LocalAiVcRuntimeStager.RequiredFiles,
                fileName => Assert.True(File.Exists(Path.Combine(installDirectory, fileName))));
            return Task.FromResult(new LlamaRuntimeInspection(true, null));
        }
    }

    private sealed class VcRuntimeAbsentInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(
            string installDirectory,
            LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken)
        {
            Assert.DoesNotContain(
                LocalAiVcRuntimeStager.RequiredFiles,
                fileName => File.Exists(Path.Combine(installDirectory, fileName)));
            return Task.FromResult(new LlamaRuntimeInspection(false, "missing VC runtime"));
        }
    }

    /// <summary>Accepts the runtime but cancels the install as inspection returns.</summary>
    private sealed class CancellingRuntimeInspector(CancellationTokenSource cancellation) : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(
            string installDirectory,
            LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromResult(new LlamaRuntimeInspection(true, null));
        }
    }

    private sealed class AcceptingModelVerifier : ILocalAiModelFileVerifier
    {
        public Task<bool> VerifyActiveAsync(
            LocalAiResolvedInstall install,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> VerifyLegacyCompatibilityAsync(
            LocalAiResolvedInstall install,
            LocalAiPaths paths,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> VerifyAdditionalAssetAsync(
            LocalAiResolvedInstall install,
            string cachedAssetPath,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class RejectingModelVerifier : ILocalAiModelFileVerifier
    {
        public Task<bool> VerifyActiveAsync(
            LocalAiResolvedInstall install,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> VerifyLegacyCompatibilityAsync(
            LocalAiResolvedInstall install,
            LocalAiPaths paths,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> VerifyAdditionalAssetAsync(
            LocalAiResolvedInstall install,
            string cachedAssetPath,
            PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class CompleteModelRepairStep(string localDataDirectory, LocalInferencePlan plan) : SetupStep
    {
        public override string Id => "complete-model-repair";
        public override string DisplayName => "Complete model repair";

        public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
        {
            LocalAiComponentIdentity component = LlamaRuntimeInstaller.Component(plan.Runtime);
            Assert.True(LocalAiPathPolicy.TryResolve(
                localDataDirectory,
                component,
                out LocalAiSetupPaths setupPaths,
                out string error), error);
            HuggingFaceRevisionSource source =
                Assert.IsType<HuggingFaceRevisionSource>(plan.Model.Weights.Source);
            Assert.True(LocalAiPathPolicy.TryGetModelPaths(
                setupPaths,
                source.RepositoryId,
                source.RevisionSha,
                plan.Model.Weights.RelativePath,
                out string legacyModelPath,
                out _,
                out error), error);
            Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(
                CacheRoot(localDataDirectory),
                source.RepositoryId,
                source.RevisionSha,
                plan.Model.Weights.RelativePath,
                out string cachedModelPath,
                out _,
                out error), error);
            ctx.LocalAiModelInstall = new HuggingFaceModelInstallResult(
                cachedModelPath,
                CacheRoot(localDataDirectory),
                HuggingFaceModelInstallDisposition.Downloaded,
                CreatedThisRun: true,
                legacyModelPath,
                LegacyCreatedThisRun: true);
            return Task.FromResult(StepResult.Ok("Model repaired."));
        }
    }

    private sealed class UpgradeCheckpointStep(
        string id,
        Func<SetupContext, bool> shouldFail) : SetupStep
    {
        public override string Id => id;
        public override string DisplayName => id;
        public override bool CanRetry => false;

        public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct) =>
            Task.FromResult(shouldFail(ctx) ? StepResult.Fail("Injected upgrade failure.") : StepResult.Ok("Checked."));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "OpenClawLocalAiRecoveryTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
