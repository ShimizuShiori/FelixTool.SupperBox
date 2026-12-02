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

    private sealed class UnusedRepositoryLauncher : IRepositoryLauncher
    {
        public void Open(RepositoryRunner runner, string repositoryPath) =>
            throw new InvalidOperationException("Configuration must not open a repository.");
    }

    private sealed class UnusedRunLauncher : IRunCommandLauncher
    {
        public void Run(string command, string workingDirectory) =>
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
