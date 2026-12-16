using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Xunit;

namespace UpdateCenter.Tests;

public sealed class NativeDependencyTests
{
    [Fact] public async Task PartialNativeTransferResumesFromExactOffset()
    {
        using var f = new Fixture(); var path = f.File("native.tgz.partial", [1,2]); path=path[..^8];
        using var network = new OfficialNetwork(new Handler(request =>
        {
            Assert.Equal(2, request.Headers.Range!.Ranges.Single().From);
            Assert.NotNull(request.Headers.Range.Ranges.Single().To);
            var response=new HttpResponseMessage(HttpStatusCode.PartialContent) {Content=new ByteArrayContent([3,4])};
            response.Content.Headers.ContentRange=new ContentRangeHeaderValue(2,3,4); return response;
        }));
        await NativeDependency.DownloadAsync(network,"https://registry.npmjs.org/native",path,default);
        Assert.Equal(new byte[] {1,2,3,4},await File.ReadAllBytesAsync(path));
    }
    [Fact] public async Task WrongNativeRangeCannotOverwritePrefix()
    {
        using var f=new Fixture(); var path=f.File("native.tgz.partial",[1,2]); path=path[..^8];
        using var network=new OfficialNetwork(new Handler(_=>
        {
            var response=new HttpResponseMessage(HttpStatusCode.PartialContent) {Content=new ByteArrayContent([3,4])};
            response.Content.Headers.ContentRange=new ContentRangeHeaderValue(1,2,4); return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(()=>NativeDependency.DownloadAsync(network,"https://registry.npmjs.org/native",path,default));
        Assert.False(File.Exists(path)); Assert.Equal(new byte[] {1,2},await File.ReadAllBytesAsync(path+".partial"));
    }
    [Fact] public async Task CompletedNativePartialCanRecoverAfterLastWrite()
    {
        using var f=new Fixture(); var path=f.File("native.tgz.partial",[1,2]); path=path[..^8];
        using var network=new OfficialNetwork(new Handler(_=>
        {
            var response=new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            response.Content.Headers.ContentRange=new ContentRangeHeaderValue(2); return response;
        }));
        await NativeDependency.DownloadAsync(network,"https://registry.npmjs.org/native",path,default);
        Assert.Equal(new byte[] {1,2},await File.ReadAllBytesAsync(path));
    }
    private sealed class Unseekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private static HttpResponseMessage Range(long start, long end, long size, byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, size);
        return response;
    }

    [Theory]
    [InlineData("units")]
    [InlineData("encoded")]
    [InlineData("length")]
    [InlineData("extra")]
    public async Task InconsistentRangeNeverExtendsTheVerifiedPrefix(string scenario)
    {
        using var f = new Fixture();
        var partial = f.File("native.tgz.partial", [1, 2]);
        var path = partial[..^8];
        using var network = new OfficialNetwork(new Handler(_ =>
        {
            var response = Range(2, 3, 4, [3, 4]);
            switch (scenario)
            {
                case "units": response.Content.Headers.ContentRange!.Unit = "items"; break;
                case "encoded": response.Content.Headers.ContentEncoding.Add("gzip"); break;
                case "length": response.Content.Headers.ContentLength = 3; break;
                case "extra":
                    response.Content = new StreamContent(new Unseekable([3, 4, 5]));
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
                    break;
            }
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(network, "https://registry.npmjs.org/native", path, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(partial));
    }

    [Fact]
    public async Task AShorter416CannotOverrideTheTotalOfThePreviousRange()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        using var network = new OfficialNetwork(new Handler(request =>
        {
            if (request.Headers.Range!.Ranges.Single().From == 0) return Range(0, 1, 4, [1, 2]);
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2);
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(network, "https://registry.npmjs.org/native", path, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(path + ".partial"));
    }

    private const string NativeUrl = "https://registry.npmjs.org/native";

    private static HttpResponseMessage TaggedRange(long start, string? tag)
    {
        var response = start == 0 ? Range(0, 1, 4, [1, 2]) : Range(2, 3, 4, [3, 4]);
        if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    [Theory]
    [InlineData("\"v2\"")]
    [InlineData("W/\"v1\"")]
    [InlineData(null)]
    public async Task ChangedOrUnconfirmedRangePreservesFirstResponse(string? tag)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        using var network = new OfficialNetwork(new Handler(request =>
        {
            var offset = request.Headers.Range!.Ranges.Single().From!.Value;
            return TaggedRange(offset, offset == 0 ? "\"v1\"" : tag);
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(network, NativeUrl, path, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    [Theory]
    [InlineData("\"v1\"", "\"v1\"")]
    [InlineData("W/\"v1\"", null)]
    public async Task OnlyStrongValidatorsAreSentForLaterRanges(string tag, string? expected)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        using var network = new OfficialNetwork(new Handler(request =>
        {
            var offset = request.Headers.Range!.Ranges.Single().From!.Value;
            Assert.Equal(offset == 0 ? null : expected, request.Headers.IfRange?.EntityTag?.ToString());
            return TaggedRange(offset, tag);
        }));
        await NativeDependency.DownloadAsync(network, NativeUrl, path, default);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    private static async Task PauseAfterFirstRange(string path, string? tag = "\"v1\"", string? integrity = null)
    {
        using var source = new CancellationTokenSource();
        using var network = new OfficialNetwork(new Handler(_ => TaggedRange(0, tag)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeDependency.DownloadAsync(network, NativeUrl, path, source.Token, new CancelOnProgress(source), integrity));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("shorter")]
    [InlineData("unexpected-end")]
    public async Task PausedTransferKeepsIdentityAndLengthAcrossRestarts(string scenario)
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        await PauseAfterFirstRange(path);
        using var stale = new OfficialNetwork(new Handler(_ =>
        {
            if (scenario == "changed") return TaggedRange(2, "\"v2\"");
            if (scenario == "shorter")
            {
                var shorter = Range(2, 2, 3, [3]);
                shorter.Headers.ETag = new("\"v1\"");
                return shorter;
            }
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2);
            response.Headers.ETag = new("\"v1\"");
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(stale, NativeUrl, path, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));

        using var matching = new OfficialNetwork(new Handler(request =>
        {
            Assert.Equal(2, request.Headers.Range!.Ranges.Single().From);
            Assert.Equal("\"v1\"", request.Headers.IfRange?.EntityTag?.Tag);
            return TaggedRange(2, "\"v1\"");
        }));
        await NativeDependency.DownloadAsync(matching, NativeUrl, path, default);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task UnrelatedUrlCannotAppendToPausedTransfer()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        await PauseAfterFirstRange(path);
        var calls = 0;
        using var network = new OfficialNetwork(new Handler(_ => { calls++; return TaggedRange(2, "\"v1\""); }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(network, NativeUrl + "-other", path, default));
        Assert.Equal(0, calls);
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
    }

    private static string Integrity(byte[] bytes) => "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

    [Fact]
    public async Task CompletedResumeStillRequiresTheExactNpmDigest()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        var offer = new ReleaseOffer(InstallKind.Npm, "0.162.1-win32-x64", NativeUrl, 4, Integrity([1, 2, 3, 4]), "{}");
        await PauseAfterFirstRange(path, null, offer.Integrity);
        using var network = new OfficialNetwork(new Handler(request =>
        {
            Assert.Equal(NativeUrl, request.RequestUri!.AbsoluteUri);
            return Range(2, 3, 4, [8, 9]);
        }));
        await NativeDependency.DownloadAsync(network, NativeUrl, path, default, integrity: offer.Integrity);
        var verifier = new PackageVerifier(network, (_, _) => Task.CompletedTask);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => verifier.VerifyNativeAsync(path, offer, default));
        Assert.Contains("integrity mismatch", error.Message);
        Assert.Equal(new byte[] { 1, 2, 8, 9 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task IntegrityChangeCannotReuseUntaggedRanges()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        var original = Integrity([1, 2, 3, 4]);
        await PauseAfterFirstRange(path, null, original);

        var calls = 0;
        using var second = new OfficialNetwork(new Handler(_ => { calls++; return TaggedRange(2, null); }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(second, NativeUrl, path, default, integrity: Integrity([1, 2, 8, 9])));
        Assert.Equal(0, calls);
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));

        await NativeDependency.DownloadAsync(second, NativeUrl, path, default, integrity: original);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("weak")]
    [InlineData("wildcard")]
    [InlineData("too-short")]
    public async Task InvalidResumeRecordLeavesExistingBytesUntouched(string scenario)
    {
        using var f = new Fixture();
        var path = f.File("native.tgz.partial", [1, 2])[..^8];
        var checkpoint = path + ".checkpoint.json";
        var tag = scenario switch { "weak" => "W/\"v1\"", "wildcard" => "*", _ => "\"v1\"" };
        if (scenario == "truncated") File.WriteAllText(checkpoint, "{");
        else Data.Write(checkpoint, new { Url = NativeUrl, ETag = tag, Length = scenario == "too-short" ? 1 : 4 });
        var before = File.ReadAllText(checkpoint);
        using var network = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependency.DownloadAsync(network, NativeUrl, path, default));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path + ".partial"));
        Assert.Equal(before, File.ReadAllText(checkpoint));
    }

    [Fact]
    public async Task CancelledDownloadCannotReportCachedPackageAsCompleted()
    {
        using var f = new Fixture();
        var path = f.File("native.tgz", [1, 2]);
        using var network = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeDependency.DownloadAsync(network, NativeUrl, path, new CancellationToken(true)));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".partial"));
    }

    private sealed class CancelOnProgress(CancellationTokenSource source) : IProgress<string>
    {
        public void Report(string value) => source.Cancel();
    }

    [Fact]
    public async Task CancellationAfterLastRangeLeavesRecoverableBytes()
    {
        using var f = new Fixture();
        using var source = new CancellationTokenSource();
        var path = Path.Combine(f.Root, "native.tgz");
        using var network = new OfficialNetwork(new Handler(_ => Range(0, 1, 2, [1, 2])));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NativeDependency.DownloadAsync(network, "https://registry.npmjs.org/native", path, source.Token, new CancelOnProgress(source)));
        Assert.False(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(path + ".partial"));

        using var offline = new OfficialNetwork(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        await NativeDependency.DownloadAsync(offline, NativeUrl, path, default);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task MultipleShortRangesReassembleOnceInOrder()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Root, "native.tgz");
        using var network = new OfficialNetwork(new Handler(request =>
            request.Headers.Range!.Ranges.Single().From == 0 ? Range(0, 1, 4, [1, 2]) : Range(2, 3, 4, [3, 4])));
        await NativeDependency.DownloadAsync(network, "https://registry.npmjs.org/native", path, default);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(path));
    }
}
