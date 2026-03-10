using System.CommandLine;
using System.Text.Json;
using SkillValidator.Models;
using SkillValidator.Services;
using SkillValidator.Utilities;
using GitHub.Copilot.SDK;

namespace SkillValidator.Commands;

public static class ValidateCommand
{
    public static RootCommand Create()
    {
        var pathsArg = new Argument<string[]>("paths") { Description = "Paths to skill directories or parent directories", Arity = ArgumentArity.OneOrMore };
        var minImprovementOpt = new Option<double>("--min-improvement") { Description = "Minimum improvement score to pass (0-1)", DefaultValueFactory = _ => 0.1 };
        var requireCompletionOpt = new Option<bool>("--require-completion") { Description = "Fail if skill regresses task completion", DefaultValueFactory = _ => true };
        var requireEvalsOpt = new Option<bool>("--require-evals") { Description = "Fail if skill has no tests/eval.yaml" };
        var verdictWarnOnlyOpt = new Option<bool>("--verdict-warn-only") { Description = "Treat verdict failures as warnings (exit 0). Execution errors, --require-evals, and spec conformance violations still fail." };
        var verboseOpt = new Option<bool>("--verbose") { Description = "Show detailed per-scenario breakdowns" };
        var modelOpt = new Option<string>("--model") { Description = "Model to use for agent runs", DefaultValueFactory = _ => "claude-opus-4.6" };
        var judgeModelOpt = new Option<string?>("--judge-model") { Description = "Model to use for judging (defaults to --model)" };
        var judgeModeOpt = new Option<string>("--judge-mode") { Description = "Judge mode: pairwise, independent, or both", DefaultValueFactory = _ => "pairwise" };
        var runsOpt = new Option<int>("--runs") { Description = "Number of runs per scenario for averaging", DefaultValueFactory = _ => 5 };
        var parallelSkillsOpt = new Option<int>("--parallel-skills") { Description = "Max concurrent skills to evaluate", DefaultValueFactory = _ => 1 };
        var parallelScenariosOpt = new Option<int>("--parallel-scenarios") { Description = "Max concurrent scenarios per skill", DefaultValueFactory = _ => 1 };
        var parallelRunsOpt = new Option<int>("--parallel-runs") { Description = "Max concurrent runs per scenario", DefaultValueFactory = _ => 1 };
        var judgeTimeoutOpt = new Option<int>("--judge-timeout") { Description = "Judge timeout in seconds", DefaultValueFactory = _ => 300 };
        var confidenceLevelOpt = new Option<double>("--confidence-level") { Description = "Confidence level for statistical intervals (0-1)", DefaultValueFactory = _ => 0.95 };
        var resultsDirOpt = new Option<string>("--results-dir") { Description = "Directory to save results to", DefaultValueFactory = _ => ".skill-validator-results" };
        var testsDirOpt = new Option<string?>("--tests-dir") { Description = "Directory containing test subdirectories" };
        var reporterOpt = new Option<string[]>("--reporter") { Description = "Reporter (console, json, junit, markdown). Can be repeated.", AllowMultipleArgumentsPerToken = true };
        var noOverfittingCheckOpt = new Option<bool>("--no-overfitting-check") { Description = "Disable LLM-based overfitting analysis (on by default)" };
        var overfittingFixOpt = new Option<bool>("--overfitting-fix") { Description = "Generate a fixed eval.yaml with improved rubric items/assertions" };

        var command = new RootCommand("Validate that agent skills meaningfully improve agent performance")
        {
            pathsArg,
            minImprovementOpt,
            requireCompletionOpt,
            requireEvalsOpt,
            verdictWarnOnlyOpt,
            verboseOpt,
            modelOpt,
            judgeModelOpt,
            judgeModeOpt,
            runsOpt,
            parallelSkillsOpt,
            parallelScenariosOpt,
            parallelRunsOpt,
            judgeTimeoutOpt,
            confidenceLevelOpt,
            resultsDirOpt,
            testsDirOpt,
            reporterOpt,
            noOverfittingCheckOpt,
            overfittingFixOpt,
        };

        command.SetAction(async (parseResult, _) =>
        {
            var paths = parseResult.GetValue(pathsArg) ?? [];
            var reporterValues = parseResult.GetValue(reporterOpt) ?? [];

            var reporters = reporterValues.Length > 0
                ? reporterValues.Select(ParseReporter).ToList()
                : new List<ReporterSpec>
                {
                    new(ReporterType.Console),
                    new(ReporterType.Json),
                    new(ReporterType.Markdown),
                };

            var judgeMode = parseResult.GetValue(judgeModeOpt) switch
            {
                "independent" => JudgeMode.Independent,
                "both" => JudgeMode.Both,
                _ => JudgeMode.Pairwise,
            };

            var config = new ValidatorConfig
            {
                MinImprovement = parseResult.GetValue(minImprovementOpt),
                RequireCompletion = parseResult.GetValue(requireCompletionOpt),
                RequireEvals = parseResult.GetValue(requireEvalsOpt),
                Verbose = parseResult.GetValue(verboseOpt),
                Model = parseResult.GetValue(modelOpt) ?? "claude-opus-4.6",
                JudgeModel = parseResult.GetValue(judgeModelOpt) ?? parseResult.GetValue(modelOpt) ?? "claude-opus-4.6",
                JudgeMode = judgeMode,
                Runs = Math.Max(1, parseResult.GetValue(runsOpt)),
                ParallelSkills = Math.Max(1, parseResult.GetValue(parallelSkillsOpt)),
                ParallelScenarios = Math.Max(1, parseResult.GetValue(parallelScenariosOpt)),
                ParallelRuns = Math.Max(1, parseResult.GetValue(parallelRunsOpt)),
                JudgeTimeout = parseResult.GetValue(judgeTimeoutOpt) * 1000,
                ConfidenceLevel = parseResult.GetValue(confidenceLevelOpt),
                VerdictWarnOnly = parseResult.GetValue(verdictWarnOnlyOpt),
                Reporters = reporters,
                SkillPaths = paths,
                ResultsDir = parseResult.GetValue(resultsDirOpt),
                TestsDir = parseResult.GetValue(testsDirOpt),
                OverfittingCheck = !parseResult.GetValue(noOverfittingCheckOpt),
                OverfittingFix = parseResult.GetValue(overfittingFixOpt),
            };

            return await Run(config);
        });

        return command;
    }

    private static ReporterSpec ParseReporter(string value) => value switch
    {
        "console" => new ReporterSpec(ReporterType.Console),
        "json" => new ReporterSpec(ReporterType.Json),
        "junit" => new ReporterSpec(ReporterType.Junit),
        "markdown" => new ReporterSpec(ReporterType.Markdown),
        _ => throw new ArgumentException($"Unknown reporter type: {value}"),
    };

    public static async Task<int> Run(ValidatorConfig config)
    {
        // Validate model early
        try
        {
            var client = await AgentRunner.GetSharedClient(config.Verbose);
            var models = await RetryHelper.ExecuteWithRetry(
                async _ => await client.ListModelsAsync(),
                label: "ListModels",
                maxRetries: 3,
                baseDelayMs: 2_000,
                totalTimeoutMs: 60_000);
            var modelIds = models.Select(m => m.Id).ToList();
            var modelsToValidate = new List<string> { config.Model };
            if (config.JudgeModel != config.Model) modelsToValidate.Add(config.JudgeModel);

            foreach (var m in modelsToValidate)
            {
                if (!modelIds.Contains(m))
                {
                    Console.Error.WriteLine($"Invalid model: \"{m}\"\nAvailable models: {string.Join(", ", modelIds)}");
                    return 1;
                }
            }

            Console.WriteLine($"Using model: {config.Model}" +
                (config.JudgeModel != config.Model ? $", judge: {config.JudgeModel}" : "") +
                $", judge-mode: {config.JudgeMode}");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Failed to validate model: {error}");
            return 1;
        }

        if (config.Verbose)
            Console.WriteLine($"Results dir: {config.ResultsDir}");

        // Discover skills
        var allSkills = new List<SkillInfo>();
        foreach (var path in config.SkillPaths)
        {
            var skills = await SkillDiscovery.DiscoverSkills(path, config.TestsDir);
            allSkills.AddRange(skills);
        }

        if (allSkills.Count == 0)
        {
            Console.Error.WriteLine("No skills found in the specified paths.");
            return 1;
        }

        Console.WriteLine($"Found {allSkills.Count} skill(s)\n");

        // Group skills by their plugin — standalone skills are errors
        var (pluginGroups, pluginErrors) = SkillDiscovery.GroupSkillsByPlugin(allSkills);
        foreach (var error in pluginErrors)
            Console.Error.WriteLine($"\x1b[31m❌ {error}\x1b[0m");
        if (pluginErrors.Count > 0 && allSkills.Count == pluginErrors.Count)
        {
            Console.Error.WriteLine("\x1b[31mAll skills are standalone (no plugin.json found) — nothing to evaluate.\x1b[0m");
            return 1;
        }

        // Check per-plugin aggregate description size
        var aggregateFailures = CheckAggregateDescriptionLimits(allSkills);
        if (aggregateFailures.Count > 0)
        {
            foreach (var failure in aggregateFailures)
                Console.Error.WriteLine($"\x1b[31m❌ {failure}\x1b[0m");
            return 1;
        }

        // Validate plugins (plugin.json) reachable from the given paths
        IReadOnlyList<PluginInfo> plugins;
        try
        {
            plugins = SkillDiscovery.DiscoverPlugins(config.SkillPaths);
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"\x1b[31m❌ Malformed plugin.json: {ex.Message}\x1b[0m");
            return 1;
        }
        bool hasPluginErrors = false;
        foreach (var plugin in plugins)
        {
            var result = PluginValidator.ValidatePlugin(plugin);
            foreach (var warning in result.Warnings)
                Console.WriteLine($"\x1b[33m⚠  [plugin:{result.Name}] {warning}\x1b[0m");
            foreach (var error in result.Errors)
            {
                Console.Error.WriteLine($"\x1b[31m❌ [plugin:{result.Name}] {error}\x1b[0m");
                hasPluginErrors = true;
            }
        }
        if (plugins.Count > 0)
            Console.WriteLine($"Validated {plugins.Count} plugin(s)");

        // Validate agents (.agent.md) reachable from the given paths
        var agents = await SkillDiscovery.DiscoverAgents(config.SkillPaths);
        bool hasAgentErrors = false;
        foreach (var agent in agents)
        {
            var profile = AgentProfiler.AnalyzeAgent(agent);
            foreach (var warning in profile.Warnings)
                Console.WriteLine($"\x1b[33m⚠  [agent:{profile.Name}] {warning}\x1b[0m");
            foreach (var error in profile.Errors)
            {
                Console.Error.WriteLine($"\x1b[31m❌ [agent:{profile.Name}] {error}\x1b[0m");
                hasAgentErrors = true;
            }
        }
        if (agents.Count > 0)
            Console.WriteLine($"Validated {agents.Count} agent(s)\n");

        if (hasPluginErrors || hasAgentErrors)
        {
            Console.Error.WriteLine("\x1b[31mAgent/plugin spec conformance failures — fix the errors above.\x1b[0m");
            return 1;
        }

        // Check for orphaned test directories (tests/ entries with no matching plugin/skill)
        var repoRoot = SkillDiscovery.FindRepoRoot(config.SkillPaths);
        bool hasOrphanErrors = false;
        if (repoRoot is not null)
        {
            var orphans = SkillDiscovery.FindOrphanedTestDirectories(repoRoot);
            foreach (var orphan in orphans)
            {
                Console.Error.WriteLine($"\x1b[31m❌ {orphan}\x1b[0m");
                hasOrphanErrors = true;
            }
        }

        if (hasOrphanErrors)
        {
            Console.Error.WriteLine("\x1b[31mOrphaned test directories found — remove them or create the matching plugin/skill.\x1b[0m");
            return 1;
        }

        // Pre-create CopilotClients for each plugin (with --plugin-dir)
        // If the CLI doesn't support --plugin-dir, gracefully disable plugin runs.
        foreach (var (pluginRoot, _) in pluginGroups)
        {
            try
            {
                await AgentRunner.GetPluginClient(pluginRoot, config.Verbose);
            }
            catch (IOException ex) when (ex.Message.Contains("plugin-dir", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("\x1b[33m⚠  CLI does not support --plugin-dir; plugin-context runs will be skipped.\x1b[0m");
                Console.WriteLine($"\x1b[2m   ({ex.Message.ReplaceLineEndings(" ").Trim()})\x1b[0m");
                config.PluginRunsEnabled = false;
                break;
            }
        }

        if (config.Runs < 5)
            Console.WriteLine($"\x1b[33m⚠  Running with {config.Runs} run(s). For statistically significant results, use --runs 5 or higher.\x1b[0m");

        bool usePairwise = config.JudgeMode is JudgeMode.Pairwise or JudgeMode.Both;

        using var spinner = new Spinner();
        using var skillLimit = new ConcurrencyLimiter(config.ParallelSkills);

        // Evaluate skills
        spinner.Start($"Evaluating {allSkills.Count} skill(s)...");
        var skillTasks = allSkills.Select(skill =>
            skillLimit.RunAsync(() => EvaluateSkill(skill, config, usePairwise, spinner)));
        var settled = await Task.WhenAll(skillTasks.Select(async t =>
        {
            try { return (Result: await t, Error: (Exception?)null); }
            catch (Exception ex) { return (Result: (SkillVerdict?)null, Error: ex); }
        }));
        spinner.Stop();

        var verdicts = new List<SkillVerdict>();
        var rejectionMessages = new List<string>();
        foreach (var (result, error) in settled)
        {
            if (result is not null)
            {
                verdicts.Add(result);
            }
            else if (error is not null)
            {
                rejectionMessages.Add(error.Message);
            }
        }

        await Reporter.ReportResults(verdicts, config.Reporters, config.Verbose,
            config.Model, config.JudgeModel, config.ResultsDir,
            rejectedCount: rejectionMessages.Count);

        if (rejectionMessages.Count > 0)
        {
            Console.Error.WriteLine($"\x1b[31m❗ {rejectionMessages.Count} skill(s) failed with execution errors:\x1b[0m");
            foreach (var msg in rejectionMessages)
                Console.Error.WriteLine($"\x1b[31m   • {msg}\x1b[0m");
            Console.Error.WriteLine();
        }

        await AgentRunner.StopAllClients();
        await AgentRunner.CleanupWorkDirs();

        // Always fail on execution errors, even in --verdict-warn-only mode
        if (rejectionMessages.Count > 0) return 1;

        var allPassed = verdicts.All(v => v.Passed);
        if (config.VerdictWarnOnly && !allPassed)
        {
            // In --verdict-warn-only mode, suppress verdict failures except missing_eval
            // (which is controlled by --require-evals and should remain fatal) and
            // spec_conformance_failure (structural violation that must always block).
            var onlyWarnableFailures = verdicts.All(
                v => v.Passed || (v.FailureKind != "missing_eval" && v.FailureKind != "spec_conformance_failure"));
            if (onlyWarnableFailures) return 0;
        }

        return allPassed ? 0 : 1;
    }

    /// <summary>
    /// Groups skills by plugin (derived from path) and checks that the aggregate
    /// description length per plugin does not exceed the limit.
    /// </summary>
    internal static List<string> CheckAggregateDescriptionLimits(IReadOnlyList<SkillInfo> skills)
    {
        var failures = new List<string>();

        // Group by plugin: convention is plugins/{plugin}/skills/{skill}/
        // Derive plugin name by finding the "skills" ancestor directory.
        var pluginGroups = skills
            .GroupBy(s => DerivePluginName(s.Path))
            .Where(g => g.Key is not null);

        foreach (var group in pluginGroups)
        {
            int totalChars = group.Sum(s => s.Description.Length);
            if (totalChars > SkillProfiler.MaxAggregateDescriptionLength)
            {
                failures.Add(
                    $"Plugin '{group.Key}' aggregate description size is {totalChars:N0} characters — " +
                    $"maximum is {SkillProfiler.MaxAggregateDescriptionLength:N0}.");
            }
        }

        return failures;
    }

    /// <summary>
    /// Derives the plugin name from a skill path by walking up to find the
    /// "skills" directory and returning its parent directory name.
    /// e.g. "plugins/dotnet-msbuild/skills/build-perf" → "dotnet-msbuild"
    /// </summary>
    internal static string? DerivePluginName(string skillPath)
    {
        var fullPath = Path.GetFullPath(skillPath);
        var dir = new DirectoryInfo(fullPath);
        while (dir is not null)
        {
            if (string.Equals(dir.Name, "skills", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
                return dir.Parent.Name;
            dir = dir.Parent;
        }
        return null;
    }

    private static async Task<SkillVerdict?> EvaluateSkill(
        SkillInfo skill,
        ValidatorConfig config,
        bool usePairwise,
        Spinner spinner)
    {
        var prefix = $"[{skill.Name}]";
        var log = (string msg) => spinner.Log($"{prefix} {msg}");

        if (skill.EvalConfig is null)
        {
            if (config.RequireEvals)
            {
                return new SkillVerdict
                {
                    SkillName = skill.Name,
                    SkillPath = skill.Path,
                    Passed = false,
                    Scenarios = [],
                    OverallImprovementScore = 0,
                    Reason = "No tests/eval.yaml found (required by --require-evals)",
                    FailureKind = "missing_eval",
                };
            }
            log("⏭  Skipping (no tests/eval.yaml)");
            return null;
        }

        if (skill.EvalConfig.Scenarios.Count == 0)
        {
            log("⏭  Skipping (eval.yaml has no scenarios)");
            return null;
        }

        log("🔍 Evaluating...");

        var profile = SkillProfiler.AnalyzeSkill(skill);
        log($"📊 {SkillProfiler.FormatProfileLine(profile)}");
        foreach (var error in profile.Errors)
            log($"   ❌ {error}");
        foreach (var warning in SkillProfiler.FormatProfileWarnings(profile))
            log(warning);

        if (profile.Errors.Count > 0)
        {
            return new SkillVerdict
            {
                SkillName = skill.Name,
                SkillPath = skill.Path,
                Passed = false,
                Scenarios = [],
                OverallImprovementScore = 0,
                Reason = string.Join(" ", profile.Errors),
                FailureKind = "spec_conformance_failure",
            };
        }

        // Launch overfitting check in parallel with scenario execution
        var workDir = Path.GetTempPath();
        Task<OverfittingResult?> overfittingTask = Task.FromResult<OverfittingResult?>(null);
        if (config.OverfittingCheck && skill.EvalConfig is not null)
        {
            log("🔍 Running overfitting check (parallel)...");
            overfittingTask = Services.OverfittingJudge.Analyze(skill, new OverfittingJudgeOptions(
                config.JudgeModel, config.Verbose, config.JudgeTimeout, workDir));
        }

        bool singleScenario = skill.EvalConfig!.Scenarios.Count == 1;
        using var scenarioLimit = new ConcurrencyLimiter(config.ParallelScenarios);

        var scenarioTasks = skill.EvalConfig.Scenarios.Select(scenario =>
            scenarioLimit.RunAsync(() => ExecuteScenario(scenario, skill, config, usePairwise, singleScenario, spinner)));
        var comparisons = (await Task.WhenAll(scenarioTasks)).ToList();

        // Await overfitting result (non-fatal — never blocks an otherwise-successful evaluation)
        OverfittingResult? overfittingResult = null;
        try
        {
            overfittingResult = await overfittingTask;
            if (overfittingResult is not null)
                log($"🔍 Overfitting: {overfittingResult.Score:F2} ({overfittingResult.Severity})");
        }
        catch (Exception ex)
        {
            log($"⚠️ Overfitting check failed: {ex.Message}");
        }

        var verdict = Comparator.ComputeVerdict(skill, comparisons, config.MinImprovement, config.RequireCompletion, config.ConfidenceLevel);
        verdict.ProfileWarnings = profile.Warnings;
        verdict.OverfittingResult = overfittingResult;

        // Optional: generate fixed eval.yaml
        if (config.OverfittingFix && overfittingResult is { Severity: not OverfittingSeverity.Low })
        {
            try
            {
                await Services.OverfittingJudge.GenerateFix(skill, overfittingResult, new OverfittingJudgeOptions(
                    config.JudgeModel, config.Verbose, config.JudgeTimeout, workDir));
                log("📝 Generated eval.fixed.yaml with suggested improvements");
            }
            catch (Exception ex)
            {
                log($"⚠️ Failed to generate overfitting fix: {ex.Message}");
            }
        }

        var notActivatedIsolated = comparisons.Where(c => c.SkillActivationIsolated is { Activated: false } && c.ExpectActivation).ToList();
        var notActivatedPlugin = comparisons.Where(c => c.SkillActivationPlugin is { Activated: false } && c.ExpectActivation).ToList();
        var expectedNotActivated = comparisons.Where(c =>
            (c.SkillActivationIsolated is { Activated: false } || c.SkillActivationPlugin is { Activated: false }) && !c.ExpectActivation).ToList();

        if (expectedNotActivated.Count > 0)
        {
            var names = string.Join(", ", expectedNotActivated.Select(c => c.ScenarioName));
            log($"\x1b[36mℹ️  Skill correctly NOT activated in negative-test scenario(s): {names}\x1b[0m");
        }

        if (notActivatedIsolated.Count > 0)
        {
            var names = string.Join(", ", notActivatedIsolated.Select(c => c.ScenarioName));
            log($"\x1b[33m⚠️  Skill NOT activated (isolated) in: {names}\x1b[0m");
            verdict.SkillNotActivated = true;
            verdict.Passed = false;
            verdict.FailureKind = "skill_not_activated";
            verdict.Reason += $" [NOT ACTIVATED (isolated) in {notActivatedIsolated.Count} scenario(s)]";
        }
        if (notActivatedPlugin.Count > 0)
        {
            var names = string.Join(", ", notActivatedPlugin.Select(c => c.ScenarioName));
            log($"\x1b[33m⚠️  Skill NOT activated (plugin) in: {names}\x1b[0m");
            verdict.SkillNotActivated = true;
            verdict.Passed = false;
            verdict.FailureKind = "skill_not_activated";
            verdict.Reason += $" [NOT ACTIVATED (plugin) in {notActivatedPlugin.Count} scenario(s)]";
        }

        var timedOutScenarios = comparisons.Where(c => c.TimedOut).ToList();
        if (timedOutScenarios.Count > 0)
        {
            var names = string.Join(", ", timedOutScenarios.Select(c => c.ScenarioName));
            log($"\x1b[33m⏰ Execution timed out in scenario(s): {names}\x1b[0m");
        }

        log($"{(verdict.Passed ? "✅" : "❌")} Done (score: {verdict.OverallImprovementScore * 100:F1}%)");
        return verdict;
    }

    private static async Task<ScenarioComparison> ExecuteScenario(
        EvalScenario scenario,
        SkillInfo skill,
        ValidatorConfig config,
        bool usePairwise,
        bool singleScenario,
        Spinner spinner)
    {
        var tag = singleScenario ? $"[{skill.Name}]" : $"[{skill.Name}/{scenario.Name}]";
        var scenarioLog = (string msg) => spinner.Log($"{tag} {msg}");
        using var runLimit = new ConcurrencyLimiter(config.ParallelRuns);

        if (!singleScenario)
            scenarioLog("📋 Starting scenario");

        var runTasks = Enumerable.Range(0, config.Runs).Select(i =>
            runLimit.RunAsync(() => ExecuteRun(i, scenario, skill, config, usePairwise, singleScenario, spinner)));
        var runResults = await Task.WhenAll(runTasks);

        scenarioLog($"✓ All {config.Runs} run(s) complete");

        var baselineRuns = runResults.Select(r => r.Baseline).ToList();
        var isolatedRuns = runResults.Select(r => r.SkilledIsolated).ToList();
        var pluginRuns = runResults.Select(r => r.SkilledPlugin).Where(r => r is not null).Cast<RunResult>().ToList();
        bool hasPluginRuns = pluginRuns.Count > 0;
        var perRunPairwise = runResults.Select(r => r.Pairwise).ToList();

        // Per-run improvement scores — effective score is min(isolated, plugin)
        var perRunIsolatedScores = new List<double>();
        var perRunPluginScores = new List<double>();
        for (int i = 0; i < baselineRuns.Count; i++)
        {
            var isoComp = Comparator.CompareScenario(scenario.Name, baselineRuns[i], isolatedRuns[i], perRunPairwise[i]);
            perRunIsolatedScores.Add(isoComp.ImprovementScore);
            if (hasPluginRuns)
            {
                var plgComp = Comparator.CompareScenario(scenario.Name, baselineRuns[i], pluginRuns[i]);
                perRunPluginScores.Add(plgComp.ImprovementScore);
            }
        }

        var perRunScores = hasPluginRuns
            ? perRunIsolatedScores.Zip(perRunPluginScores, (iso, plg) => Math.Min(iso, plg)).ToList()
            : perRunIsolatedScores;

        var avgBaseline = AverageResults(baselineRuns);
        var avgIsolated = AverageResults(isolatedRuns);
        RunResult? avgPlugin = hasPluginRuns ? AverageResults(pluginRuns) : null;
        var bestPairwise = perRunPairwise.FirstOrDefault(pw => pw?.PositionSwapConsistent == true)
            ?? perRunPairwise.FirstOrDefault();

        var isoComparison = Comparator.CompareScenario(scenario.Name, avgBaseline, avgIsolated, bestPairwise);
        ScenarioComparison? plgComparison = avgPlugin is not null
            ? Comparator.CompareScenario(scenario.Name, avgBaseline, avgPlugin)
            : null;

        // Build the combined ScenarioComparison
        var effectiveScore = plgComparison is not null
            ? Math.Min(isoComparison.ImprovementScore, plgComparison.ImprovementScore)
            : isoComparison.ImprovementScore;
        var effectiveBreakdown = plgComparison is not null && isoComparison.ImprovementScore > plgComparison.ImprovementScore
            ? plgComparison.Breakdown : isoComparison.Breakdown;

        var comparison = new ScenarioComparison
        {
            ScenarioName = scenario.Name,
            Baseline = avgBaseline,
            SkilledIsolated = avgIsolated,
            SkilledPlugin = avgPlugin,
            ImprovementScore = effectiveScore,
            IsolatedImprovementScore = isoComparison.ImprovementScore,
            PluginImprovementScore = plgComparison?.ImprovementScore ?? isoComparison.ImprovementScore,
            Breakdown = effectiveBreakdown,
            IsolatedBreakdown = isoComparison.Breakdown,
            PluginBreakdown = plgComparison?.Breakdown,
            PairwiseResult = bestPairwise,
        };
        comparison.PerRunScores = perRunScores;

        // Aggregate skill activation — isolated (always present)
        var allIsoActivations = runResults.Select(r => r.SkillActivationIsolated).ToList();

        comparison.SkillActivationIsolated = new SkillActivationInfo(
            Activated: allIsoActivations.Any(a => a.Activated),
            DetectedSkills: allIsoActivations.SelectMany(a => a.DetectedSkills).Distinct().ToList(),
            ExtraTools: allIsoActivations.SelectMany(a => a.ExtraTools).Distinct().ToList(),
            SkillEventCount: allIsoActivations.Sum(a => a.SkillEventCount));

        // Aggregate skill activation — plugin (only when plugin runs exist)
        var allPlgActivations = runResults.Select(r => r.SkillActivationPlugin).Where(a => a is not null).Cast<SkillActivationInfo>().ToList();
        if (allPlgActivations.Count > 0)
        {
            comparison.SkillActivationPlugin = new SkillActivationInfo(
                Activated: allPlgActivations.Any(a => a.Activated),
                DetectedSkills: allPlgActivations.SelectMany(a => a.DetectedSkills).Distinct().ToList(),
                ExtraTools: allPlgActivations.SelectMany(a => a.ExtraTools).Distinct().ToList(),
                SkillEventCount: allPlgActivations.Sum(a => a.SkillEventCount));
        }

        // Propagate timeout info from any run
        comparison.TimedOut = runResults.Any(r =>
            r.Baseline.Metrics.TimedOut ||
            r.SkilledIsolated.Metrics.TimedOut ||
            (r.SkilledPlugin?.Metrics.TimedOut == true));

        // Propagate expect_activation from scenario config
        comparison.ExpectActivation = scenario.ExpectActivation;

        return comparison;
    }

    private sealed record RunExecutionResult(
        RunResult Baseline,
        RunResult SkilledIsolated,
        RunResult? SkilledPlugin,
        PairwiseJudgeResult? Pairwise,
        SkillActivationInfo SkillActivationIsolated,
        SkillActivationInfo? SkillActivationPlugin);

    private static async Task<RunExecutionResult> ExecuteRun(
        int runIndex,
        EvalScenario scenario,
        SkillInfo skill,
        ValidatorConfig config,
        bool usePairwise,
        bool singleScenario,
        Spinner spinner)
    {
        var runTag = config.Runs > 1
            ? (singleScenario ? $"[{skill.Name}/{runIndex + 1}]" : $"[{skill.Name}/{scenario.Name}/{runIndex + 1}]")
            : (singleScenario ? $"[{skill.Name}]" : $"[{skill.Name}/{scenario.Name}]");
        var runLog = (string msg) => spinner.Log($"{runTag} {msg}");

        if (config.Verbose)
            runLog("running agents...");

        var pluginRoot = SkillDiscovery.FindPluginRoot(skill.Path);
        bool runPlugin = config.PluginRunsEnabled && pluginRoot is not null;

        var agentTasks = new List<Task<RunMetrics>>
        {
            // 1. Baseline: no plugin, no skills — vanilla agent
            AgentRunner.RunAgent(new RunOptions(scenario, null, skill.EvalPath, config.Model, config.Verbose,
                PluginRoot: null, Log: runLog)),
            // 2. Skilled-isolated: single skill only (current behavior)
            AgentRunner.RunAgent(new RunOptions(scenario, skill, skill.EvalPath, config.Model, config.Verbose,
                PluginRoot: null, Log: runLog)),
        };
        if (runPlugin)
        {
            // 3. Skilled-plugin: entire plugin loaded via --plugin-dir
            agentTasks.Add(AgentRunner.RunAgent(new RunOptions(scenario, skill, skill.EvalPath, config.Model, config.Verbose,
                PluginRoot: pluginRoot, Log: runLog)));
        }
        var results = await Task.WhenAll(agentTasks);
        var baselineMetrics = results[0];
        var isolatedMetrics = results[1];
        var pluginMetrics = runPlugin ? results[2] : null;

        // Evaluate assertions on all runs
        if (scenario.Assertions is { Count: > 0 })
        {
            baselineMetrics.AssertionResults = await AssertionEvaluator.EvaluateAssertions(scenario.Assertions, baselineMetrics.AgentOutput, baselineMetrics.WorkDir);
            isolatedMetrics.AssertionResults = await AssertionEvaluator.EvaluateAssertions(scenario.Assertions, isolatedMetrics.AgentOutput, isolatedMetrics.WorkDir);
            if (pluginMetrics is not null)
                pluginMetrics.AssertionResults = await AssertionEvaluator.EvaluateAssertions(scenario.Assertions, pluginMetrics.AgentOutput, pluginMetrics.WorkDir);
        }

        // Evaluate constraints on all runs
        var baselineConstraints = AssertionEvaluator.EvaluateConstraints(scenario, baselineMetrics);
        var isolatedConstraints = AssertionEvaluator.EvaluateConstraints(scenario, isolatedMetrics);
        baselineMetrics.AssertionResults = [..baselineMetrics.AssertionResults, ..baselineConstraints];
        isolatedMetrics.AssertionResults = [..isolatedMetrics.AssertionResults, ..isolatedConstraints];
        if (pluginMetrics is not null)
        {
            var pluginConstraints = AssertionEvaluator.EvaluateConstraints(scenario, pluginMetrics);
            pluginMetrics.AssertionResults = [..pluginMetrics.AssertionResults, ..pluginConstraints];
        }

        // Task completion
        if (scenario.Assertions is { Count: > 0 } || baselineConstraints.Count > 0)
        {
            baselineMetrics.TaskCompleted = baselineMetrics.AssertionResults.All(a => a.Passed);
            isolatedMetrics.TaskCompleted = isolatedMetrics.AssertionResults.All(a => a.Passed);
            if (pluginMetrics is not null)
                pluginMetrics.TaskCompleted = pluginMetrics.AssertionResults.All(a => a.Passed);
        }
        else
        {
            baselineMetrics.TaskCompleted = baselineMetrics.ErrorCount == 0;
            isolatedMetrics.TaskCompleted = isolatedMetrics.ErrorCount == 0;
            if (pluginMetrics is not null)
                pluginMetrics.TaskCompleted = pluginMetrics.ErrorCount == 0;
        }

        // Judge runs independently (failures are non-fatal)
        var judgeOpts = new JudgeOptions(config.JudgeModel, config.Verbose, config.JudgeTimeout, baselineMetrics.WorkDir, skill.Path);

        var baselineJudgeTask = Services.Judge.JudgeRun(scenario, baselineMetrics, judgeOpts);
        var isolatedJudgeTask = Services.Judge.JudgeRun(
            scenario, isolatedMetrics, judgeOpts with { WorkDir = isolatedMetrics.WorkDir });
        Task<JudgeResult>? pluginJudgeTask = pluginMetrics is not null
            ? Services.Judge.JudgeRun(scenario, pluginMetrics, judgeOpts with { WorkDir = pluginMetrics.WorkDir })
            : null;

        var baselineJudge = await SafeJudge(baselineJudgeTask, "baseline", runLog);
        var isolatedJudge = await SafeJudge(isolatedJudgeTask, "isolated", runLog);
        JudgeResult? pluginJudge = pluginJudgeTask is not null
            ? await SafeJudge(pluginJudgeTask, "plugin", runLog) : null;

        var baselineResult = new RunResult(baselineMetrics, baselineJudge);
        var isolatedResult = new RunResult(isolatedMetrics, isolatedJudge);
        RunResult? pluginResult = pluginMetrics is not null && pluginJudge is not null
            ? new RunResult(pluginMetrics, pluginJudge) : null;

        // Pairwise judging — compare baseline vs worse-scoring skilled run
        PairwiseJudgeResult? pairwise = null;
        if (usePairwise)
        {
            // Pick the worse-scoring skilled run for pairwise; use isolated if no plugin run
            var worseSkilled = (pluginJudge is not null && isolatedJudge.OverallScore > pluginJudge.OverallScore)
                ? pluginMetrics! : isolatedMetrics;
            try
            {
                pairwise = await Services.PairwiseJudge.Judge(
                    scenario, baselineMetrics, worseSkilled,
                    new PairwiseJudgeOptions(config.JudgeModel, config.Verbose, config.JudgeTimeout, baselineMetrics.WorkDir, skill.Path));
            }
            catch (Exception error)
            {
                runLog($"⚠️  Pairwise judge failed: {error}");
            }
        }

        // Skill activation — check both skilled runs independently
        var isolatedActivation = MetricsCollector.ExtractSkillActivation(
            isolatedMetrics.Events, baselineMetrics.ToolCallBreakdown);

        runLog(isolatedActivation.Activated
            ? $"🔌 Skill activated (isolated): skills={string.Join(", ", isolatedActivation.DetectedSkills)}"
            : "⚠️  Skill NOT activated (isolated)");

        SkillActivationInfo? pluginActivation = null;
        if (pluginMetrics is not null)
        {
            pluginActivation = MetricsCollector.ExtractSkillActivation(
                pluginMetrics.Events, baselineMetrics.ToolCallBreakdown);
            runLog(pluginActivation.Activated
                ? $"🔌 Skill activated (plugin): skills={string.Join(", ", pluginActivation.DetectedSkills)}"
                : "⚠️  Skill NOT activated (plugin)");
        }

        if (config.Verbose)
            runLog("✓ complete");

        return new RunExecutionResult(baselineResult, isolatedResult, pluginResult, pairwise,
            isolatedActivation, pluginActivation);
    }

    private static async Task<JudgeResult> SafeJudge(Task<JudgeResult> task, string label, Action<string> runLog)
    {
        try
        {
            return await task;
        }
        catch (Exception error)
        {
            var shortMsg = SanitizeErrorMessage(error.Message);
            runLog($"\x1b[33m⚠️  Judge ({label}) failed, using fallback scores: {shortMsg}\x1b[0m");
            return new JudgeResult([], 3, $"Judge failed: {shortMsg}");
        }
    }

    private static RunResult AverageResults(List<RunResult> runs)
    {
        if (runs.Count == 1) return runs[0];

        static double Avg(IEnumerable<double> nums) => nums.Average();
        static int AvgRound(IEnumerable<int> nums) => (int)Math.Round(nums.Average());

        var avgMetrics = new RunMetrics
        {
            TokenEstimate = AvgRound(runs.Select(r => r.Metrics.TokenEstimate)),
            ToolCallCount = AvgRound(runs.Select(r => r.Metrics.ToolCallCount)),
            ToolCallBreakdown = runs[0].Metrics.ToolCallBreakdown,
            TurnCount = AvgRound(runs.Select(r => r.Metrics.TurnCount)),
            WallTimeMs = (long)Math.Round(runs.Average(r => r.Metrics.WallTimeMs)),
            ErrorCount = AvgRound(runs.Select(r => r.Metrics.ErrorCount)),
            TimedOut = runs.Any(r => r.Metrics.TimedOut),
            AssertionResults = runs[^1].Metrics.AssertionResults,
            TaskCompleted = runs.Any(r => r.Metrics.TaskCompleted),
            AgentOutput = runs[^1].Metrics.AgentOutput,
            Events = runs[^1].Metrics.Events,
            WorkDir = runs[^1].Metrics.WorkDir,
        };

        var avgJudge = new JudgeResult(
            runs[0].JudgeResult.RubricScores.Select((s, i) => new RubricScore(
                s.Criterion,
                Math.Round(Avg(runs.Select(r => i < r.JudgeResult.RubricScores.Count ? r.JudgeResult.RubricScores[i].Score : 3)) * 10) / 10,
                s.Reasoning)).ToList(),
            Math.Round(Avg(runs.Select(r => r.JudgeResult.OverallScore)) * 10) / 10,
            runs[^1].JudgeResult.OverallReasoning);

        return new RunResult(avgMetrics, avgJudge);
    }

    /// <summary>
    /// Collapses multiline error messages to single-line and truncates to a reasonable length
    /// so they don't bloat console/markdown reports.
    /// </summary>
    private static string SanitizeErrorMessage(string? message)
    {
        var raw = message ?? "unknown error";
        var singleLine = raw.ReplaceLineEndings(" ");
        return singleLine.Length > 150 ? singleLine[..150] + "…" : singleLine;
    }
}
