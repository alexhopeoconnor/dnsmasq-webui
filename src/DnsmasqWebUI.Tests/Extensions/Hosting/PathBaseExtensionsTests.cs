using DnsmasqWebUI.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DnsmasqWebUI.Tests.Extensions.Hosting;

public sealed class PathBaseExtensionsTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("/", "")]
    [InlineData("/dns", "/dns")]
    [InlineData(" /dns/ ", "/dns")]
    public void Normalize_ReturnsExpectedPathBase(string? input, string expected) =>
        Assert.Equal(expected, PathBaseExtensions.Normalize(input).Value ?? "");

    [Theory]
    [InlineData("dns")]
    [InlineData("https://example.test/dns")]
    [InlineData("/dns?x=1")]
    [InlineData("/dns#fragment")]
    public void Normalize_RejectsNonPathValues(string value) =>
        Assert.Throws<InvalidOperationException>(() => PathBaseExtensions.Normalize(value));

    [Theory]
    [InlineData("/dns/hosts", "/dns", "/hosts")]
    [InlineData("/hosts", "/dns", "/hosts")]
    [InlineData("/dns", "/dns", "")]
    public async Task UseConfiguredPathBase_MapsPreservedAndStrippedPrefixes(
        string requestPath,
        string expectedPathBase,
        string expectedPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Application:PathBase"] = "/dns" })
            .Build();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var builder = new ApplicationBuilder(services);
        string? pathBase = null;
        string? path = null;
        builder.UseConfiguredPathBase(configuration);
        builder.Run(context =>
        {
            pathBase = context.Request.PathBase.Value;
            path = context.Request.Path.Value;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = requestPath;
        await builder.Build()(context);

        Assert.Equal(expectedPathBase, pathBase);
        Assert.Equal(expectedPath, path);
    }
}
