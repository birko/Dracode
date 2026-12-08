using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The environment a project's command starts with (TASK-245, layer 1, every OS): none of the server's secrets (it used to
/// inherit them all, and <c>env</c> printed them), only what a build needs to find its tools, with HOME, TEMP and every
/// package cache in the project's own <c>.sandbox</c> folder, so no project reaches the server's HOME or another
/// project's caches.
/// </summary>
public class CommandEnvironmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dracode_cmdenv_{Guid.NewGuid():N}", ".sandbox");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true); } catch { }
    }

    private static readonly Dictionary<string, string?> Server = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "/usr/local/bin:/usr/bin",
        ["LANG"] = "C.UTF-8",
        ["KOBOLDLAIR_MASTER_KEY"] = "secret-master",
        ["Authentication__Jwt__Secret"] = "secret-jwt",
        ["OPENAI_API_KEY"] = "sk-secret",
        ["ZHIPU_API_KEY"] = "zai-secret",
        ["HOME"] = "/data/home",
        ["ASPNETCORE_URLS"] = "http://0.0.0.0:8080",
        ["SystemRoot"] = @"C:\Windows",
        ["ComSpec"] = @"C:\Windows\system32\cmd.exe",
        ["PATHEXT"] = ".COM;.EXE;.BAT",
    };

    [Fact]
    public void No_secret_of_the_server_reaches_a_command()
    {
        var env = CommandEnvironment.For(_root, Server);

        env.Values.Should().NotContain(v => v != null && v.Contains("secret"));
        env.Keys.Should().NotContain(["KOBOLDLAIR_MASTER_KEY", "Authentication__Jwt__Secret", "OPENAI_API_KEY", "ZHIPU_API_KEY", "ASPNETCORE_URLS"]);
    }

    [Fact]
    public void What_a_build_needs_to_find_its_tools_is_kept()
    {
        var env = CommandEnvironment.For(_root, Server);

        env["PATH"].Should().Be("/usr/local/bin:/usr/bin");
        env["LANG"].Should().Be("C.UTF-8");
        env["SystemRoot"].Should().Be(@"C:\Windows", "a Windows process needs it to start");
        env["ComSpec"].Should().Be(@"C:\Windows\system32\cmd.exe");
    }

    [Fact]
    public void Home_temp_and_every_package_cache_are_the_projects_own()
    {
        var env = CommandEnvironment.For(_root, Server);

        foreach (var key in new[] { "HOME", "USERPROFILE", "TMP", "TEMP", "TMPDIR", "XDG_CACHE_HOME", "npm_config_cache",
                     "NUGET_PACKAGES", "DOTNET_CLI_HOME", "PIP_CACHE_DIR", "APPDATA", "LOCALAPPDATA" })
        {
            env[key].Should().StartWith(_root, $"{key} is inside the project's sandbox folder");
            Directory.Exists(env[key]).Should().BeTrue($"{key} exists for the tool that uses it");
        }
        env["HOME"].Should().NotBe("/data/home");
    }

    [Fact]
    public void Tools_are_told_not_to_ask_or_phone_home()
    {
        var env = CommandEnvironment.For(_root, Server);

        env["CI"].Should().Be("true");
        env["DOTNET_CLI_TELEMETRY_OPTOUT"].Should().Be("1");
        env["DOTNET_NOLOGO"].Should().Be("1");
    }
}
