namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// How to choose an agent type (TASK-328): what each registered type is for, and the rules to apply in order.
    /// Taken from the retired Wyrm delegator's prompt and given to the places that really choose one: Wyvern's analysis
    /// (every task's <c>agentType</c>), Wyvern's reassignment after a <c>wrong_agent_type</c> escalation, and Wyrm's
    /// pre-analysis (<c>RecommendedAgentTypes</c>). It goes in a user message, never a system prompt. The types and
    /// their groups come from <see cref="AgentTypeValidator.PromptGroups"/>; a registered type missing from
    /// <see cref="Descriptions"/> fails AgentTypePromptTests.
    /// </summary>
    public static class AgentTypeGuide
    {
        /// <summary>What each agent type is for, one line each.</summary>
        internal static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>
        {
            ["csharp"] = "C# and .NET (ASP.NET Core, Entity Framework, Blazor, MAUI, WPF)",
            ["cpp"] = "C++ development (modern C++, STL, CMake, performance optimization)",
            ["assembler"] = "Assembly language (x86/x64, ARM, low-level programming)",
            ["php"] = "PHP development (Laravel, Symfony, WordPress, PSR standards)",
            ["python"] = "Python (Django, Flask, FastAPI, data science, machine learning)",
            ["javascript"] = "Vanilla JavaScript (Node.js, DOM, no frameworks)",
            ["typescript"] = "Vanilla TypeScript (Node.js, DOM, no frameworks)",
            ["react"] = "React ecosystem (hooks, components, state management, Next.js)",
            ["angular"] = "Angular framework (TypeScript, RxJS, dependency injection)",
            ["html"] = "HTML markup (semantic HTML5, accessibility, SEO, structure)",
            ["css"] = "CSS styling (Grid, Flexbox, animations, responsive design)",
            ["svg"] = "Scalable vector graphics (icons, illustrations, interactive graphics)",
            ["bitmap"] = "Raster images (JPEG, PNG, WebP, photo editing, compression)",
            ["image"] = "General image tasks (both vector and raster, format conversion)",
            ["media"] = "Multimedia (video, audio, formats, streaming, optimization)",
            ["debug"] = "Debugging and troubleshooting (error investigation, root cause analysis)",
            ["test"] = "Testing and QA (unit tests, integration tests, test automation)",
            ["refactor"] = "Code restructuring (improving design without changing behavior)",
            ["documentation"] = "Technical writing (README, API docs, guides)",
            ["diagramming"] = "Technical diagrams (UML, ERD, DFD, flowcharts, architecture)",
            ["coding"] = "General-purpose (multi-language, no clear specialization — use only when no specialist fits)",
        };

        /// <summary>The selection rules, in the order they apply.</summary>
        internal const string Rules = """
            Choose in this order:
            1. **Technology-first**: if the task names a specific tech, pick that specialist.
               "React" → **react** · "C#"/".NET" → **csharp** · "Python" → **python** · "Angular" → **angular** · etc.
            2. **File extension**: `.tsx`/`.jsx` → **react** · `.html` → **html** · `.css` → **css** · `.svg` → **svg**
            3. **Goal** (when no tech is named): diagrams → **diagramming** · styling/layout → **css** (or **html** for structure) · icons/illustrations → **svg** · photo editing → **bitmap** · video/audio → **media**
            4. **Quality/process**: testing/QA → **test** · debugging → **debug** · restructuring → **refactor** · README/docs → **documentation**
            5. **Several technologies**: pick the primary one.
               "React component with CSS" → **react** (CSS is secondary) · "TypeScript React app" → **react** (framework wins over language) · "Node.js API with TypeScript" → **typescript** (no framework, language wins) · "Python script to generate SVG" → **python** (SVG is the output, Python the implementation)
            6. **Fallback**: truly ambiguous, multi-language, or no specialist fits → **coding**
            """;

        /// <summary>
        /// The guide: each registered type with what it is for, under its group, then the rules. Types in
        /// <paramref name="exclude"/> (a reassignment's tried types) are left out of the list.
        /// </summary>
        public static string Text(IEnumerable<string>? exclude = null)
        {
            var skip = new HashSet<string>(exclude ?? [], StringComparer.OrdinalIgnoreCase);
            var groups = AgentTypeValidator.PromptGroups
                .Select(g => (g.Group, Types: g.Types.Where(t => !skip.Contains(t)).ToList()))
                .Where(g => g.Types.Count > 0)
                .Select(g => $"**{g.Group}**\n" + string.Join("\n", g.Types.Select(t =>
                    $"- **{t}**: {(Descriptions.TryGetValue(t, out var d) ? d : t)}")));
            return "Agent types:\n\n" + string.Join("\n\n", groups) + "\n\n" + Rules.Replace("\r\n", "\n");
        }
    }
}
