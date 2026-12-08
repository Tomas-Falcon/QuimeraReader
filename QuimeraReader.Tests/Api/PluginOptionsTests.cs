using Microsoft.Extensions.Configuration;
using QuimeraReader.API.Plugins;
using Xunit;

namespace QuimeraReader.Tests.Api;

public class PluginOptionsTests
{
    private static PluginOptions Parse(string? plugins, string? dev)
    {
        var values = new Dictionary<string, string?>();
        if (plugins != null) values[PluginOptions.EnabledVariable] = plugins;
        if (dev != null) values[PluginOptions.DevVariable] = dev;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return PluginOptions.FromConfiguration(config);
    }

    [Fact]
    public void Defaults_to_everything_off()
    {
        Parse(null, null).Should().Be(new PluginOptions(false, false));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("1")]
    [InlineData("enabled")]
    [InlineData(" on ")]
    public void Accepts_common_truthy_values(string value)
    {
        Parse(value, value).Should().Be(new PluginOptions(true, true));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("nope")]
    public void Anything_else_is_off(string value)
    {
        Parse(value, null).Enabled.Should().BeFalse();
    }

    [Fact]
    public void Dev_mode_requires_plugins_enabled()
    {
        Parse("false", "true").Should().Be(new PluginOptions(false, false));
        Parse("true", "false").Should().Be(new PluginOptions(true, false));
    }
}
