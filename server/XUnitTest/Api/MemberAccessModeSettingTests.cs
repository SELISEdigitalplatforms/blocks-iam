using Api.Security;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.ApiTests;

/// <summary>
/// <c>MemberAccessMode</c> from configuration, like the root tenant guard mode: the configured value reaches the
/// environment variable Genesis reads, a variable that is already set wins, and no value leaves the check <c>Off</c>.
/// </summary>
public class MemberAccessModeSettingTests
{
    private readonly Dictionary<string, string?> _environment = new();

    private string? Apply(Dictionary<string, string?> values) =>
        MemberAccessModeSetting.Apply(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            name => _environment.GetValueOrDefault(name),
            (name, value) => _environment[name] = value);

    // What Genesis makes of the variable once the setting ran.
    private MemberAccessSettings Resolve(ILogger? logger = null) =>
        MemberAccessSettings.Resolve(logger, name => _environment.GetValueOrDefault(name));

    [Theory]
    [InlineData("Audit", MemberAccessMode.Audit)]
    [InlineData("Enforce", MemberAccessMode.Enforce)]
    [InlineData("Off", MemberAccessMode.Off)]
    public void H1_configured_mode_is_used_when_the_environment_has_none(string configured, MemberAccessMode expected)
    {
        Apply(new() { ["MemberAccessMode"] = configured }).Should().Be(configured);

        _environment["MemberAccessMode"].Should().Be(configured);
        Resolve().Mode.Should().Be(expected);
    }

    [Fact]
    public void H2_an_environment_variable_that_is_already_set_wins()
    {
        _environment["MemberAccessMode"] = "Audit";

        Apply(new() { ["MemberAccessMode"] = "Enforce" }).Should().BeNull();

        _environment["MemberAccessMode"].Should().Be("Audit");
        Resolve().Mode.Should().Be(MemberAccessMode.Audit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void H3_without_any_value_nothing_is_copied_and_the_check_is_off(string? configured)
    {
        Apply(new() { ["MemberAccessMode"] = configured }).Should().BeNull();

        _environment.Should().NotContainKey("MemberAccessMode");
        Resolve().Mode.Should().Be(MemberAccessMode.Off);
    }

    [Fact]
    public void H3_a_missing_key_copies_nothing()
    {
        Apply(new()).Should().BeNull();

        _environment.Should().BeEmpty();
    }

    [Fact]
    public void The_value_is_trimmed()
    {
        Apply(new() { ["MemberAccessMode"] = " Audit " }).Should().Be("Audit");

        _environment["MemberAccessMode"].Should().Be("Audit");
    }

    [Theory]
    [InlineData("Audited")]
    [InlineData("on")]
    [InlineData("2")]
    public void C9_an_unknown_value_runs_without_the_check_and_logs_one_warning(string configured)
    {
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        Apply(new() { ["MemberAccessMode"] = configured });

        Resolve(logger.Object).Mode.Should().Be(MemberAccessMode.Off);
        logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void Null_configuration_is_refused()
    {
        var act = () => MemberAccessModeSetting.Apply(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void The_defaults_read_and_write_the_process_environment()
    {
        // A name of its own, so no other test or the real check sees it.
        const string probe = "Probe";
        var before = Environment.GetEnvironmentVariable(MemberAccessModeSetting.Key);
        try
        {
            Environment.SetEnvironmentVariable(MemberAccessModeSetting.Key, null);
            MemberAccessModeSetting.Apply(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MemberAccessMode"] = probe }).Build())
                .Should().Be(probe);
            Environment.GetEnvironmentVariable(MemberAccessModeSetting.Key).Should().Be(probe);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MemberAccessModeSetting.Key, before);
        }
    }

    [Fact]
    public void The_key_is_the_name_Genesis_reads()
    {
        MemberAccessModeSetting.Key.Should().Be("MemberAccessMode");
    }
}
