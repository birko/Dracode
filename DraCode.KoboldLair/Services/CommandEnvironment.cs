namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The environment a project's command starts with (TASK-245, layer 1, every OS). A command used to inherit the
    /// server's whole environment, its secrets included (the JWT secret, the master key, provider keys); now it gets only
    /// what a build needs to find its tools, and HOME, TEMP and every package cache in the project's own sandbox folder,
    /// so it reaches neither the server's HOME (its data-protection keys) nor another project's caches.
    /// </summary>
    public static class CommandEnvironment
    {
        /// <summary>Taken from the server as they are: where tools live, the locale, and what a Windows process needs.</summary>
        private static readonly string[] Kept =
        [
            "PATH", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "TZ", "TERM",
            // Windows: a process does not start, or finds no tools, without these
            "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT", "OS", "NUMBER_OF_PROCESSORS",
            "PROCESSOR_ARCHITECTURE", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
            "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        ];

        /// <summary>
        /// The environment for a command of the project whose sandbox folder is <paramref name="sandboxRoot"/>, from the
        /// server's environment (<paramref name="server"/>; the process's own when null). Creates the folders it names, in a
        /// sandbox folder that ignores itself in git: a new project's is inside its repository (TASK-396).
        /// </summary>
        public static Dictionary<string, string?> For(string sandboxRoot, IReadOnlyDictionary<string, string?>? server = null)
        {
            server ??= System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.OrdinalIgnoreCase);

            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in Kept)
            {
                if (server.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
                    env[key] = value;
            }

            string Dir(params string[] parts)
            {
                var path = Path.Combine([sandboxRoot, .. parts]);
                Directory.CreateDirectory(path);
                return path;
            }

            var home = Dir("home");
            var ignore = Path.Combine(sandboxRoot, ".gitignore");
            if (!File.Exists(ignore))
                AtomicText.Write(ignore, "*\n");
            var tmp = Dir("tmp");
            env["HOME"] = home;
            env["USERPROFILE"] = home;
            env["APPDATA"] = Dir("home", "AppData", "Roaming");
            env["LOCALAPPDATA"] = Dir("home", "AppData", "Local");
            env["TMP"] = tmp;
            env["TEMP"] = tmp;
            env["TMPDIR"] = tmp;
            env["XDG_CACHE_HOME"] = Dir("home", ".cache");
            env["XDG_CONFIG_HOME"] = Dir("home", ".config");
            env["XDG_DATA_HOME"] = Dir("home", ".local", "share");
            env["npm_config_cache"] = Dir("home", ".npm");
            env["NUGET_PACKAGES"] = Dir("home", ".nuget", "packages");
            env["DOTNET_CLI_HOME"] = home;
            env["PIP_CACHE_DIR"] = Dir("home", ".cache", "pip");

            // Nothing asks a question nobody can answer, and nothing reports home
            env["CI"] = "true";
            env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            env["DOTNET_NOLOGO"] = "1";
            env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            return env;
        }
    }
}
