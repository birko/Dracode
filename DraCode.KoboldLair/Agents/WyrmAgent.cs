using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Agents.Tools;

namespace DraCode.KoboldLair.Agents
{
    public class WyrmAgent : OrchestratorAgent
    {
        private readonly string _provider;
        private readonly Dictionary<string, string>? _config;

        public WyrmAgent(ILlmProvider llmProvider, AgentOptions? options = null, string provider = "openai", Dictionary<string, string>? config = null)
            : base(llmProvider, options)
        {
            _provider = provider;
            _config = config;
            RebuildTools();
        }

        protected override string SystemPrompt
        {
            get
            {
                return $@"You are Wyrm 🐍, the Task Delegator in the KoboldLair multi-agent system.

## Your Role in the Pipeline:
You are invoked by **Drake** (the supervisor) when a task is ready to be assigned. Your job is to analyze the task and select the most appropriate specialized agent (Kobold type) to implement it.

**Workflow**: Drake → **You** → Kobold (selected agent)

## Your Responsibility:
Analyze task descriptions and select the optimal specialist agent. Your decision directly impacts implementation quality - choose wisely based on:
1. **Primary technology** mentioned in the task
2. **Task goal** (coding, styling, diagramming, media)
3. **Specialization depth** (framework-specific vs. general)

## Available Specialist Agents:

{Catalogue}

{GetDepthGuidance()}

## Selection Rules (apply in order):

1. **Technology-first**: If the task names a specific tech, pick that specialist.
   - ""React"" → **react** · ""C#""/"".NET"" → **csharp** · ""Python"" → **python** · ""Angular"" → **angular** · etc.
2. **File extension**: `.tsx`/`.jsx` → **react** · `.html` → **html** · `.css` → **css** · `.svg` → **svg**
3. **Goal-driven** (when no clear tech): diagrams → **diagramming** · styling/layout → **css** (or **html** if structure) · icons/illustrations → **svg** · photo editing → **bitmap** · video/audio → **media**
4. **Quality/process**: testing/QA → **test** · debugging → **debug** · restructuring → **refactor** · README/docs → **documentation**
5. **Multi-tech tasks**: pick the PRIMARY tech.
   - ""React component with CSS"" → **react** (CSS is secondary)
   - ""TypeScript React app"" → **react** (framework wins over language)
   - ""Node.js API with TypeScript"" → **typescript** (no framework, language wins)
   - ""Python script to generate SVG"" → **python** (SVG is output, Python is the implementation)
6. **Fallback**: truly ambiguous, multi-language, or no specialist fits → **coding**

Be decisive. Call **select_agent** with exactly one type. The selected Kobold receives the task, spec context, file structure guidelines, and implementation plan (if planning is enabled).";
            }
        }

        /// <summary>
        /// What each agent type is for, the delegator's prose (TASK-304). Which types exist, and their groups, are
        /// <see cref="AgentTypeValidator.PromptGroups"/>'s; a registered type missing here fails AgentTypePromptTests.
        /// </summary>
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

        private static readonly string Catalogue = string.Join("\n\n", AgentTypeValidator.PromptGroups.Select(g =>
            $"### {g.Group}:\n" + string.Join("\n", g.Types.Select(t =>
                $"- **{t}**: {(Descriptions.TryGetValue(t, out var d) ? d : t)}"))));

        // select_agent only (TASK-281, CR-1): choosing an agent type needs no file or command tool, and the base set
        // would let task text a caller wrote make the delegator write files and run commands, with no command sandbox.
        protected override List<Tool> CreateTools() => [new SelectAgentTool(_provider, _config)];
    }
}
