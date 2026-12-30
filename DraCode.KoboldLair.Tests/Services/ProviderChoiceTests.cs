using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>Choosing the provider and model of an agent, in the service and through Keeper's <c>user_settings</c> (TASK-383).</summary>
public class ProviderChoiceTests : IDisposable
{
    private readonly string _settings = Path.Combine(Path.GetTempPath(), $"dracode_choice_{Guid.NewGuid():N}.json");
    private readonly ProviderConfigurationService _svc;
    private readonly UserSettingsTool _tool;

    public ProviderChoiceTests()
    {
        ProviderConfig Provider(string name, string type) => new()
        {
            Name = name, Type = type, DefaultModel = name + "-model", IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"]
        };
        _svc = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance, Options.Create(new KoboldLairConfiguration
        {
            DefaultProvider = "main", Providers = [Provider("main", "ollama"), Provider("Lan2", "vllm")]
        }), _settings);
        _tool = new UserSettingsTool(_svc.GetUserSettings, _svc.SetProviderForAgent, _svc.SetProviderForKoboldAgentType, null);
    }

    public void Dispose() => File.Delete(_settings);

    private Task<string> UseAsync(string action, string agentType, string? provider, string? model = null)
    {
        var input = new Dictionary<string, object> { ["action"] = action, ["agent_type"] = agentType };
        if (provider != null) input["provider"] = provider;
        if (model != null) input["model"] = model;
        return _tool.ExecuteAsync("", input);
    }

    [Theory]
    [InlineData("Lan2", null, "Lan2-model")] // another provider: the Kobolds' model is not its own
    [InlineData("Lan2", "typed", "typed")]
    [InlineData("main", null, "kobold-model")] // the Kobolds' own provider
    [InlineData(null, "typed", "typed")]
    public void A_kobold_types_model_belongs_to_its_provider(string? provider, string? model, string expected)
    {
        _svc.SetProviderForAgent("kobold", "main", "kobold-model");
        _svc.SetProviderForKoboldAgentType("csharp", provider, model);

        _svc.GetProviderSettingsForKoboldAgentType("csharp").config["model"].Should().Be(expected);
        _svc.GetProviderSettingsForKoboldAgentType("python").config["model"].Should().Be("kobold-model");
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Default")]
    public async Task Default_puts_a_role_back_on_the_default_provider(string word)
    {
        _svc.SetProviderForAgent("wyvern", "Lan2", "typed");

        (await UseAsync("set_provider", "wyvern", word)).Should().StartWith("Cleared");

        var settings = _svc.GetUserSettings();
        settings.WyvernProvider.Should().BeNull();
        settings.WyvernModel.Should().BeNull();
        _svc.GetProviderSettingsForAgent("wyvern").config["model"].Should().Be("main-model");
    }

    [Theory]
    [InlineData("Lan2")]
    [InlineData("lan2")]
    public async Task A_provider_with_capitals_in_its_name_can_be_chosen_in_any_case(string typed)
    {
        (await UseAsync("set_provider", "dragon", typed)).Should().StartWith("Set Dragon").And.Contain(typed);
        (await UseAsync("set_kobold_type", "csharp", typed)).Should().StartWith("Set Kobold");

        _svc.GetUserSettings().DragonProvider.Should().Be("Lan2", "the configured spelling is stored");
        _svc.GetProviderSettingsForAgent("dragon").provider.Should().Be("vllm");
        _svc.GetProviderSettingsForKoboldAgentType("csharp").provider.Should().Be("vllm");
    }

    [Fact]
    public async Task A_model_alone_for_a_kobold_type_is_said_to_be_set()
    {
        (await UseAsync("set_kobold_type", "csharp", null, "typed")).Should().Contain("'typed'").And.NotContain("Cleared");
        _svc.GetProviderSettingsForKoboldAgentType("csharp").config["model"].Should().Be("typed");

        (await UseAsync("set_kobold_type", "csharp", "default")).Should().StartWith("Cleared");
        _svc.GetUserSettings().KoboldAgentTypeSettings.Should().BeEmpty();
    }
}
