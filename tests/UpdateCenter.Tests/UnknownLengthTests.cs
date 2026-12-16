using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace UpdateCenter.Tests;

public sealed class UnknownLengthTests
{
    private sealed class Unseekable(byte[] bytes, int limit) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(limit, buffer.Length)], cancellationToken);
    }

    private static HttpResponseMessage Response(byte[] bytes, bool known = false, int limit = int.MaxValue)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = known ? new ByteArrayContent(bytes) : new StreamContent(new Unseekable(bytes, limit)) };
        response.Headers.ETag = new("\"one\"");
        return response;
    }
    private static ReleaseOffer Desktop(long size, bool estimate) => new(InstallKind.DesktopMsix, "0.0.0.0", OfficialNetwork.DesktopUrl, size, ETag: "\"one\"", SizeIsEstimate: estimate);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingHeadLengthDownloadsActualBytesAndRecordsCleanEof(bool getHasLength)
    {
        using var f = new Fixture();
        using var network = new OfficialNetwork(new Handler(request => request.Method == HttpMethod.Head ? Response([]) : Response([1, 2, 3], getHasLength)));
        var offer = await network.CheckAsync(InstallKind.DesktopMsix, default);
        Assert.True(offer.SizeIsEstimate);
        Assert.Equal(PackageDownloader.MaximumBytes, offer.Size);
        var path = Path.Combine(f.Root, "package");
        await new PackageDownloader(network).DownloadAsync(offer, path, null, default);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.Equal(3, Data.Read<DownloadCheckpoint>(path + ".checkpoint.json")!.Length);
    }

    [Fact]
    public async Task ExactHeadLengthStillWorksWhenGetLengthIsMissing()
    {
        using var f = new Fixture(); using var network = new OfficialNetwork(new Handler(_ => Response([1, 2, 3])));
        var path = Path.Combine(f.Root, "package");
        await new PackageDownloader(network).DownloadAsync(Desktop(3, false), path, null, default);
        Assert.Equal(3, new FileInfo(path).Length);
    }

    [Theory]
    [InlineData(536870912)]
    [InlineData(2147483648)]
    public async Task KnownSizesHaveNoMagicValueExemption(long size)
    {
        using var f = new Fixture(); using var network = new OfficialNetwork(new Handler(_ => Response([1, 2, 3], true)));
        var path = Path.Combine(f.Root, "package");
        await Assert.ThrowsAsync<InvalidDataException>(() => new PackageDownloader(network).DownloadAsync(Desktop(size, false), path, null, default));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task UnknownLengthDoesNotIgnoreOfferEtag()
    {
        using var f = new Fixture(); using var network = new OfficialNetwork(new Handler(_ => { var response = Response([1]); response.Headers.ETag = new("\"changed\""); return response; }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new PackageDownloader(network).DownloadAsync(Desktop(PackageDownloader.MaximumBytes, true), Path.Combine(f.Root, "package"), null, default));
    }

    private sealed class CancelProgress(CancellationTokenSource source) : IProgress<string>
    { public void Report(string value) => source.Cancel(); }

    [Fact]
    public async Task CancelledUnknownLengthPrefixResumesWithVerifiedRange()
    {
        using var f = new Fixture(); var path = Path.Combine(f.Root, "package");
        var bytes = Enumerable.Range(0, 200000).Select(i => (byte)i).ToArray();
        using (var source = new CancellationTokenSource())
        using (var network = new OfficialNetwork(new Handler(_ => Response(bytes))))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PackageDownloader(network).DownloadAsync(Desktop(PackageDownloader.MaximumBytes, true), path, new CancelProgress(source), source.Token));
        }
        Assert.False(File.Exists(path));
        Assert.Null(Data.Read<DownloadCheckpoint>(path + ".checkpoint.json")!.Length);
        var prefix = File.ReadAllBytes(path + ".partial");
        Assert.InRange(prefix.Length, 1, bytes.Length - 1);
        using var resumed = new OfficialNetwork(new Handler(request =>
        {
            Assert.Equal(prefix.Length, request.Headers.Range!.Ranges.Single().From);
            Assert.Equal("\"one\"", request.Headers.IfRange!.EntityTag!.Tag);
            var response = Response(bytes[prefix.Length..], true);
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(prefix.Length, bytes.Length - 1, bytes.Length);
            return response;
        }));
        await new PackageDownloader(resumed).DownloadAsync(Desktop(PackageDownloader.MaximumBytes, true), path, null, default);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private static OfficialNetwork ResumeNetwork(ReleaseOffer offer) =>
        new(new Handler(request =>
        {
            Assert.Equal(2, request.Headers.Range!.Ranges.Single().From);
            Assert.Equal(offer.ETag, request.Headers.IfRange!.EntityTag!.Tag);
            var response = Response([3, 4], true);
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
            return response;
        }));

    [Fact]
    public async Task MatchingResumeCheckpointCanStayOpenForReading()
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(4, false);
        var checkpoint = path + ".checkpoint.json";
        Data.Write(checkpoint, new DownloadCheckpoint(offer.Url, offer.ETag, 4));
        using var reader = File.OpenRead(checkpoint);
        using var network = ResumeNetwork(offer);

        await new PackageDownloader(network).DownloadAsync(offer, path, null, default);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(f.Root, "*.tmp"));
    }

    [Fact]
    public async Task FailedCheckpointReplacementPreservesPrefixAndCleansUpTemporaryFile()
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(PackageDownloader.MaximumBytes, true);
        var checkpoint = path + ".checkpoint.json";
        var original = new DownloadCheckpoint(offer.Url, offer.ETag, null);
        Data.Write(checkpoint, original);
        using var network = ResumeNetwork(offer);
        var downloader = new PackageDownloader(network);
        using (File.OpenRead(checkpoint))
        {
            var error = await Record.ExceptionAsync(() => downloader.DownloadAsync(offer, path, null, default));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(original, Data.Read<DownloadCheckpoint>(checkpoint));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(f.Root, "*.tmp"));
        }

        await downloader.DownloadAsync(offer, path, null, default);
        Assert.Equal(original with { Length = 4 }, Data.Read<DownloadCheckpoint>(checkpoint));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task OverlongRangeCannotBePromotedAsCompleteOnRetry()
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(4, false);
        Data.Write(path + ".checkpoint.json", new DownloadCheckpoint(offer.Url, offer.ETag, 4));
        var requests = 0;
        using var network = new OfficialNetwork(new Handler(request =>
        {
            Assert.Equal(2, request.Headers.Range!.Ranges.Single().From);
            // The first read exactly reaches the declared end. Only the next read
            // reveals a surplus byte, so this response cannot certify completion.
            var response = ++requests == 1 ? Response([8, 9, 10], limit: 2) : Response([3, 4]);
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
            return response;
        }));
        var downloader = new PackageDownloader(network);
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(offer, path, null, default));
        Assert.False(File.Exists(path));

        await downloader.DownloadAsync(offer, path, null, default);
        Assert.Equal(2, requests);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task CancelledResumeDoesNotPromoteCompletedPartial()
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(2, false);
        Data.Write(path + ".checkpoint.json", new DownloadCheckpoint(offer.Url, offer.ETag, 2));
        using var network = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PackageDownloader(network).DownloadAsync(offer, path, null, new CancellationToken(true)));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    [Fact]
    public async Task CancelledFinalWriteRemainsRecoverable()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "package");
        var offer = Desktop(2, false);
        using var source = new CancellationTokenSource();
        using var network = new OfficialNetwork(new Handler(_ => Response([1, 2], true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PackageDownloader(network).DownloadAsync(offer, path, new CancelProgress(source), source.Token));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));

        using var offline = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await new PackageDownloader(offline).DownloadAsync(offer, path, null, default);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task EncodedRangeLeavesSavedPrefixUntouched()
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(4, false);
        Data.Write(path + ".checkpoint.json", new DownloadCheckpoint(offer.Url, offer.ETag, 4));
        using var network = new OfficialNetwork(new Handler(_ =>
        {
            var response = Response([3, 4]);
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PackageDownloader(network).DownloadAsync(offer, path, null, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("invalid")]
    [InlineData("W/\"one\"")]
    public async Task InvalidTagCannotIdentifyCompletedPartial(string tag)
    {
        using var f = new Fixture();
        var path = f.File("package.partial", [1, 2])[..^8];
        var offer = Desktop(2, false) with { ETag = null };
        Data.Write(path + ".checkpoint.json", new DownloadCheckpoint(offer.Url, tag, 2));
        using var network = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PackageDownloader(network).DownloadAsync(offer, path, null, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    [Fact]
    public async Task UnknownStreamCannotExceedKnownLength()
    {
        using var f = new Fixture(); using var network = new OfficialNetwork(new Handler(_ => Response([1, 2, 3, 4])));
        var path = Path.Combine(f.Root, "package");
        await Assert.ThrowsAsync<InvalidDataException>(() => new PackageDownloader(network).DownloadAsync(Desktop(3, false), path, null, default));
        Assert.False(File.Exists(path));
    }
}
