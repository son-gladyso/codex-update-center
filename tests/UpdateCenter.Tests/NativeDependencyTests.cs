using System.Net;
using System.Net.Http.Headers;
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
