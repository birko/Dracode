using DraCode.KoboldLair.Models.Agents;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The verification steps of a project for which Wyrm gave none (TASK-397), from the build files its code folder holds.
    /// The words of Wyrm's stack do not decide: "JavaScript" was taken for Java and "MongoDB" for Go, and a command without
    /// its build file could only fail.
    /// </summary>
    public static class VerificationStepDetector
    {
        /// <summary>How deep below the code folder a build file is looked for.</summary>
        private const int MaxDepth = 3;

        /// <summary>At most this many folders of one toolchain get steps.</summary>
        private const int MaxFolders = 5;

        private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
            { "node_modules", "bin", "obj", "dist", "build", "target", "vendor", "packages" };

        /// <param name="Files">Its build files, the preferred first: a name, or an extension starting with a dot.</param>
        /// <param name="SourceLanguage">With <paramref name="SourceExtension"/>: source files alone are enough when Wyrm names the language.</param>
        private sealed record Toolchain(string[] Files, (string CheckType, string Command, string Priority, string Description)[] Steps,
            string? SourceLanguage = null, string? SourceExtension = null);

        private static readonly Toolchain[] Toolchains =
        [
            new([".slnx", ".sln", ".csproj"],
            [
                ("build", "dotnet build", "Critical", ".NET build verification"),
                ("test", "dotnet test", "High", ".NET unit tests")
            ]),
            new(["package.json"],
            [
                ("build", "npm run build --if-present", "Critical", "Node.js build verification"),
                ("test", "npm run test --if-present", "High", "Node.js unit tests")
            ]),
            new(["pyproject.toml", "setup.py", "requirements.txt"],
            [
                ("test", "pytest", "High", "Python unit tests")
            ], "python", ".py"),
            new(["go.mod"],
            [
                ("build", "go build ./...", "Critical", "Go build verification"),
                ("test", "go test ./...", "High", "Go unit tests")
            ]),
            new(["Cargo.toml"],
            [
                ("build", "cargo build", "Critical", "Rust build verification"),
                ("test", "cargo test", "High", "Rust unit tests")
            ]),
            new(["pom.xml"],
            [
                ("build", "mvn compile -q", "Critical", "Java build verification"),
                ("test", "mvn test -q", "High", "Java unit tests")
            ]),
            new(["build.gradle", "build.gradle.kts"],
            [
                ("build", "gradle assemble -q", "Critical", "Gradle build verification"),
                ("test", "gradle test -q", "High", "Gradle unit tests")
            ]),
            new(["CMakeLists.txt"],
            [
                ("build", "cmake -S . -B build && cmake --build build --config Release", "Critical", "C++ build verification")
            ])
        ];

        /// <summary>The steps for the code in <paramref name="codeFolder"/>, each in the folder of its build file; none when it holds none.</summary>
        public static List<VerificationStepDefinition> Detect(string codeFolder, WyrmRecommendation? recommendation)
        {
            var steps = new List<VerificationStepDefinition>();
            if (!Directory.Exists(codeFolder))
                return steps;

            var files = new List<(int Depth, string Folder, string Name)>();
            Collect(codeFolder, "", 0, files);

            foreach (var toolchain in Toolchains)
            {
                foreach (var folder in FoldersOf(toolchain, files, recommendation))
                    steps.AddRange(toolchain.Steps.Select(s => new VerificationStepDefinition
                    {
                        CheckType = s.CheckType,
                        Command = s.Command,
                        Priority = s.Priority,
                        Description = s.Description,
                        TimeoutSeconds = 600,
                        WorkingDirectory = folder.Length == 0 ? null : folder
                    }));
            }
            return steps;
        }

        /// <summary>The folders nearest the top that hold the toolchain's preferred build file.</summary>
        private static List<string> FoldersOf(Toolchain toolchain, List<(int Depth, string Folder, string Name)> files,
            WyrmRecommendation? recommendation)
        {
            foreach (var wanted in toolchain.Files)
            {
                var found = files.Where(f => wanted[0] == '.'
                    ? f.Name.EndsWith(wanted, StringComparison.OrdinalIgnoreCase)
                    : f.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count > 0)
                {
                    var top = found.Min(f => f.Depth);
                    return found.Where(f => f.Depth == top).Select(f => f.Folder).Distinct()
                        .Order(StringComparer.Ordinal).Take(MaxFolders).ToList();
                }
            }

            var named = toolchain.SourceLanguage != null
                && recommendation?.RecommendedLanguages?.Any(l => string.Equals(l?.Trim(), toolchain.SourceLanguage, StringComparison.OrdinalIgnoreCase)) == true;
            return named && files.Any(f => f.Name.EndsWith(toolchain.SourceExtension!, StringComparison.OrdinalIgnoreCase)) ? [""] : [];
        }

        private static void Collect(string path, string relative, int depth, List<(int, string, string)> files)
        {
            var folder = new DirectoryInfo(path);
            try
            {
                files.AddRange(folder.EnumerateFiles().Select(f => (depth, relative, f.Name)));
                if (depth == MaxDepth)
                    return;
                foreach (var child in folder.EnumerateDirectories())
                {
                    if (child.Name.StartsWith('.') || SkippedFolders.Contains(child.Name) || child.LinkTarget != null)
                        continue;
                    Collect(child.FullName, relative.Length == 0 ? child.Name : $"{relative}/{child.Name}", depth + 1, files);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // a folder the server may not read has no build it could run
            }
        }
    }
}
