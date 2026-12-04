using System.IO;
using System.Text.Json;
using FelixTool.SupperBox.Abstractions;

namespace FelixTool.SupperBox.Tests;

public sealed class SystemConfigurationTests
{
    [Fact]
    public void NewConfiguration_IncludesDefaultRepositoryRoot()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            using var document = JsonDocument.Parse(File.ReadAllText(configuration.FilePath));

            Assert.Equal(
                [RepositoryCatalog.DefaultRoot],
                document.RootElement.GetProperty("default").GetProperty("repositories").GetProperty("roots")
                    .EnumerateArray().Select(root => root.GetString()));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_SelectsEnvironmentAndResolvesNestedVariablesInValues()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), """
                {
                  "use": "env2",
                  "env1": { "demo": { "value": "wrong" } },
                  "env2": {
                    "vars": { "root": "C:\\repos", "repo": "{root}\\foo", "template": "{0}" },
                    "demo": { "value": "{repo}\\{root} {missing} {0} {template}", "items": ["{repo}", 42] }
                  }
                }
                """);
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new CaptureCommand();
            configuration.Bind([plugin]);

            Assert.Equal(@"C:\repos\foo\C:\repos {missing} {0} {0}", plugin.Configuration.GetProperty("value").GetString());
            Assert.Equal(@"C:\repos\foo", plugin.Configuration.GetProperty("items")[0].GetString());
            Assert.Equal(42, plugin.Configuration.GetProperty("items")[1].GetInt32());
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Theory]
    [InlineData("""{"use":"missing","other":{}}""")]
    [InlineData("""{"use":42}""")]
    [InlineData("""{"use":[]}""")]
    [InlineData("""{"use":["one", 42],"one":{}}""")]
    [InlineData("""{"use":["one", ""],"one":{}}""")]
    [InlineData("""{"use":["one","missing"],"one":{}}""")]
    [InlineData("""{"use":["one","two"],"one":{},"two":null}""")]
    public void InvalidSelectedEnvironment_IsReported(string json)
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), json);
        try
        {
            Assert.Throws<InvalidDataException>(() => new SystemConfiguration(applicationData));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_MergesLayersBeforeExpandingVariables()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), """
                {
                  "use": ["common", "work"],
                  "common": {
                    "vars": { "root": "C:\\base", "repo": "{root}\\repo" },
                    "DEMO": {
                      "value": "{repo}", "nested": { "keep": true, "change": "old" },
                      "items": ["old", "keep?"], "typeSwap": { "old": true }, "nullValue": 1
                    }
                  },
                  "work": {
                    "vars": { "root": "D:\\work" },
                    "demo": {
                      "nested": { "change": "new" }, "items": ["new"], "typeSwap": "new", "nullValue": null
                    }
                  }
                }
                """);
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new CaptureCommand();
            configuration.Bind([plugin]);

            var result = plugin.Configuration;
            Assert.Equal(@"D:\work\repo", result.GetProperty("value").GetString());
            Assert.True(result.GetProperty("nested").GetProperty("keep").GetBoolean());
            Assert.Equal("new", result.GetProperty("nested").GetProperty("change").GetString());
            Assert.Equal(["new"], result.GetProperty("items").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal("new", result.GetProperty("typeSwap").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("nullValue").ValueKind);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Theory]
    [InlineData("""["one","two"]""", "second")]
    [InlineData("""["two","one"]""", "first")]
    public void Bind_LaterEnvironmentOverridesEarlierEnvironment(string use, string expected)
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"),
            """{"use":REPLACE,"one":{"demo":{"value":"first"}},"two":{"demo":{"value":"second"}}}""".Replace("REPLACE", use));
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);
            Assert.Equal(expected, plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task Reload_ReorderedLayersApplyOnlyAfterRestart()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, """{"use":["one","two"],"one":{"demo":{"value":"first"}},"two":{"demo":{"value":"second"}}}""");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);
            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(path, """{"use":["two","one"],"one":{"demo":{"value":"updated"}},"two":{"demo":{"value":"second"}}}""");

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Success, result.Message);
            Assert.Contains("restart", result.Message);
            Assert.Equal("second", plugin.Value);
            using var restarted = new SystemConfiguration(applicationData);
            var newPlugin = new ConfigurableCommand();
            restarted.Bind([newPlugin]);
            Assert.Equal("updated", newPlugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }
    [Theory]
    [InlineData("""{"vars":{"a":"{b}","b":"{a}"},"demo":{"value":"x"}}""")]
    [InlineData("""{"vars":{"0":"x"},"demo":{"value":"x"}}""")]
    [InlineData("""{"vars":{"a":1},"demo":{"value":"x"}}""")]
    public void InvalidVariables_AreReported(string json)
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), json);
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            Assert.Throws<InvalidDataException>(() => configuration.Bind([new CaptureCommand()]));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task Reload_ChangingUseKeepsOriginalEnvironmentUntilRestart()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, """{"use":"one","one":{"demo":{"value":"first"}},"two":{"demo":{"value":"second"}}}""");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);
            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(path, """{"use":"two","one":{"demo":{"value":"updated"}},"two":{"demo":{"value":"second"}}}""");

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Success, result.Message);
            Assert.Contains("restart", result.Message);
            Assert.Equal("updated", plugin.Value);
            using var restarted = new SystemConfiguration(applicationData);
            var newPlugin = new ConfigurableCommand();
            restarted.Bind([newPlugin]);
            Assert.Equal("second", newPlugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task Reload_MigratingLegacyConfigurationWaitsForRestart()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, """{"demo":{"value":"legacy"}}""");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);
            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(path, """{"use":"new","new":{"demo":{"value":"new"}}}""");

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Success, result.Message);
            Assert.Contains("restart", result.Message);
            Assert.Equal("legacy", plugin.Value);
            using var restarted = new SystemConfiguration(applicationData);
            var newPlugin = new ConfigurableCommand();
            restarted.Bind([newPlugin]);
            Assert.Equal("new", newPlugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task Reload_MergesLayeredRunConfigurationAndVariables()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        var firstRoot = Path.Combine(applicationData, "first");
        var secondRoot = Path.Combine(applicationData, "second");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(firstRoot);
        Directory.CreateDirectory(secondRoot);
        var path = Path.Combine(directory, "config.json");
        string Settings(string root) => JsonSerializer.Serialize(new
        {
            use = new[] { "common", "work" },
            common = new { vars = new { root = firstRoot }, commands = new { foo = new { command = "echo common", workingDir = "{root}", env = new { PROJECT_ROOT = "{root}" } } } },
            work = new { vars = new { root }, commands = new { foo = new { command = "echo work" } } }
        });
        File.WriteAllText(path, Settings(firstRoot));
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var launcher = new RecordingRunLauncher();
            var run = new RunCommand(launcher);
            configuration.Bind([run]);
            var arguments = new Dictionary<string, object?> { ["target"] = "foo" };
            await run.ExecuteAsync(arguments, CancellationToken.None);
            Assert.Equal("echo work", launcher.Command);
            Assert.Equal(firstRoot, launcher.WorkingDirectory);
            Assert.Equal(firstRoot, launcher.Environment["PROJECT_ROOT"]);

            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(path, Settings(secondRoot));
            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Success, result.Message);
            Assert.DoesNotContain("restart", result.Message);
            await run.ExecuteAsync(arguments, CancellationToken.None);
            Assert.Equal("echo work", launcher.Command);
            Assert.Equal(secondRoot, launcher.WorkingDirectory);
            Assert.Equal(secondRoot, launcher.Environment["PROJECT_ROOT"]);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_ExpandsVariablesBeforeRunAndRepositoryValidation()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(applicationData, "Alpha"));
        File.WriteAllText(Path.Combine(directory, "config.json"), JsonSerializer.Serialize(new
        {
            use = "work",
            work = new
            {
                vars = new { root = applicationData },
                commands = new { example = new { command = "echo {root}", workingDir = "{root}" } },
                repositories = new { roots = new[] { "{root}" } }
            }
        }));
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var catalog = new RepositoryCatalog();
            var run = new RunCommand(new UnusedRunLauncher());
            var open = new OpenWorkspaceRepositoryCommand(catalog, new UnusedRepositoryLauncher(), new RecordingRepositorySelection());
            configuration.Bind([run, open]);

            Assert.Equal($"echo {applicationData}", Assert.Single(run.GetSuggestions(0, "")).Description);
            Assert.Single(open.GetSuggestions(1, "Alpha"));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }
    [Fact]
    public async Task Reload_InvalidVariableCycleDoesNotReplacePreviousConfiguration()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var directory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, """{"use":"work","work":{"vars":{"root":"first"},"demo":{"value":"{root}"}}}""");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);
            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(path, """{"use":"work","work":{"vars":{"root":"{root}"},"demo":{"value":"{root}"}}}""");

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(result.Success);
            Assert.Contains("循环", result.Message);
            Assert.Equal("first", plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task Bind_RepositoryCommandsShareConfigurationAndHotReload()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        var filePath = Path.Combine(configurationDirectory, "config.json");
        var firstRoot = Path.Combine(applicationData, "First");
        var secondRoot = Path.Combine(applicationData, "Second");
        Directory.CreateDirectory(Path.Combine(firstRoot, "Alpha"));
        Directory.CreateDirectory(Path.Combine(secondRoot, "Beta"));
        File.WriteAllText(filePath, JsonSerializer.Serialize(new
        {
            repositories = new { roots = new[] { firstRoot, secondRoot } }
        }));

        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var catalog = new RepositoryCatalog();
            var selection = new RecordingRepositorySelection();
            var open = new OpenWorkspaceRepositoryCommand(catalog, new UnusedRepositoryLauncher(), selection);
            var branch = new NewWiBranchCommand(catalog, new UnusedGitRepositoryService(), selection);
            configuration.Bind([open, branch]);

            Assert.Equal(["Alpha", "Beta"], open.GetSuggestions(1, "").Select(item => item.Value));
            Assert.Equal(["Alpha", "Beta"], branch.GetSuggestions(0, "").Select(item => item.Value));

            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(filePath, JsonSerializer.Serialize(new
            {
                repositories = new { roots = new[] { secondRoot } }
            }));

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Success, result.Message);
            Assert.Equal(["Beta"], open.GetSuggestions(1, "").Select(item => item.Value));
            Assert.Equal(["Beta"], branch.GetSuggestions(0, "").Select(item => item.Value));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_MissingRepositorySectionPreservesExistingRoots()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        Directory.CreateDirectory(Path.Combine(applicationData, "Alpha"));
        File.WriteAllText(Path.Combine(configurationDirectory, "config.json"), "{}");
        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var catalog = new RepositoryCatalog(applicationData);
            var selection = new RecordingRepositorySelection();
            var open = new OpenWorkspaceRepositoryCommand(catalog, new UnusedRepositoryLauncher(), selection);
            var branch = new NewWiBranchCommand(catalog, new UnusedGitRepositoryService(), selection);

            configuration.Bind([open, branch]);

            Assert.Single(open.GetSuggestions(1, "Alpha"));
            Assert.Single(branch.GetSuggestions(0, "Alpha"));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_DispatchesRootPropertyByPluginNameIgnoringCase()
    {
        var applicationData = Path.Combine(
            Path.GetTempPath(),
            $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        File.WriteAllText(
            Path.Combine(configurationDirectory, "config.json"),
            """{"DEMO":{"value":"configured"}}""");

        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();

            configuration.Bind([plugin]);

            Assert.Equal("configured", plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void Bind_DispatchesExplicitConfigurationSectionName()
    {
        var applicationData = Path.Combine(
            Path.GetTempPath(),
            $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        File.WriteAllText(
            Path.Combine(configurationDirectory, "config.json"),
            """{"PAGES":{"value":"configured"}}""");

        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand("openpage", "pages");

            configuration.Bind([plugin]);

            Assert.Equal("configured", plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void InvalidJsonAtStartup_FallsBackToLastGoodSnapshotWithoutRewritingConfiguration()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        var filePath = Path.Combine(configurationDirectory, "config.json");
        File.WriteAllText(filePath, """{"demo":{"value":"good"}}""");

        try
        {
            using (var first = new SystemConfiguration(applicationData))
            {
                first.Bind([new ConfigurableCommand()]);
                Assert.Null(first.StartupWarning);
            }

            const string broken = """{"demo":{"value":""";
            File.WriteAllText(filePath, broken);

            using var second = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            second.Bind([plugin]);

            Assert.Contains("快照", second.StartupWarning);
            Assert.Equal("good", plugin.Value);
            Assert.Equal(broken, File.ReadAllText(filePath));
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void InvalidConfigurationContent_FallsBackToLastGoodSnapshot()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        var filePath = Path.Combine(configurationDirectory, "config.json");
        File.WriteAllText(filePath, """{"demo":{"value":"good"}}""");

        try
        {
            using (var first = new SystemConfiguration(applicationData))
            {
                first.Bind([new ConfigurableCommand()]);
            }

            File.WriteAllText(filePath, """{"demo":{}}""");

            using var second = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            second.Bind([plugin]);

            Assert.Contains("无法应用", second.StartupWarning);
            Assert.Contains("快照", second.StartupWarning);
            Assert.Equal("good", plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public void InvalidJsonWithoutSnapshot_StartsWithBuiltInDefaultsAndReportsWarning()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        File.WriteAllText(Path.Combine(configurationDirectory, "config.json"), """{"demo":""");

        try
        {
            using var configuration = new SystemConfiguration(applicationData);

            Assert.Contains("内置默认配置", configuration.StartupWarning);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    [Fact]
    public async Task ReloadInvalidJson_KeepsLastGoodConfigurationAndReportsLocation()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), $"SupperBoxTests-{Guid.NewGuid():N}");
        var configurationDirectory = Path.Combine(applicationData, "FelixTool.SupperBox");
        Directory.CreateDirectory(configurationDirectory);
        var filePath = Path.Combine(configurationDirectory, "config.json");
        File.WriteAllText(filePath, """{"demo":{"value":"good"}}""");

        try
        {
            using var configuration = new SystemConfiguration(applicationData);
            var plugin = new ConfigurableCommand();
            configuration.Bind([plugin]);

            var reloaded = new TaskCompletionSource<ConfigurationReloadedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            configuration.Reloaded += (_, args) => reloaded.TrySetResult(args);
            File.WriteAllText(filePath, """{"demo":{"value":""");

            var result = await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(result.Success);
            Assert.Contains("第 1 行", result.Message);
            Assert.Contains("上一次成功加载的配置", result.Message);
            Assert.Equal("good", plugin.Value);
        }
        finally
        {
            Directory.Delete(applicationData, true);
        }
    }

    private sealed class UnusedRepositoryLauncher : IRepositoryLauncher
    {
        public void Open(RepositoryRunner runner, string repositoryPath) =>
            throw new InvalidOperationException("Configuration must not open a repository.");
    }

    private sealed class RecordingRunLauncher : IRunCommandLauncher
    {
        public string? Command { get; private set; }
        public string? WorkingDirectory { get; private set; }
        public IReadOnlyDictionary<string, string> Environment { get; private set; } = new Dictionary<string, string>();
        public void Run(string command, string workingDirectory, IReadOnlyDictionary<string, string> environment)
        {
            Command = command;
            WorkingDirectory = workingDirectory;
            Environment = environment;
        }
    }

    private sealed class UnusedRunLauncher : IRunCommandLauncher
    {
        public void Run(string command, string workingDirectory, IReadOnlyDictionary<string, string> environment) =>
            throw new InvalidOperationException("Configuration must not run a command.");
    }

    private sealed class UnusedGitRepositoryService : IGitRepositoryService
    {
        public Task<string> CreateBranchFromLatestMainAsync(
            string repositoryPath,
            string branchName,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Configuration must not create a branch.");
    }

    private sealed class ConfigurableCommand(
        string name = "demo",
        string? configurationSectionName = null) : IConfigurableCommandPlugin
    {
        public string Name => name;
        public string ConfigurationSectionName => configurationSectionName ?? Name;
        public string Description => "Configurable";
        public IReadOnlyList<CommandParameter> Parameters => [];
        public string? Value { get; private set; }

        public void ApplyConfiguration(JsonElement configuration)
        {
            Value = configuration.GetProperty("value").GetString();
        }

        public Task<CommandResult> ExecuteAsync(
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(CommandResult.Ok("done"));
        }
    }

    private sealed class CaptureCommand : IConfigurableCommandPlugin
    {
        public string Name => "demo";
        public string Description => "Capture configuration";
        public IReadOnlyList<CommandParameter> Parameters => [];
        public JsonElement Configuration { get; private set; }
        public void ApplyConfiguration(JsonElement configuration) => Configuration = configuration;
        public Task<CommandResult> ExecuteAsync(
            IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken) =>
            Task.FromResult(CommandResult.Ok("done"));
    }
}
