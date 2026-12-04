using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FelixTool.SupperBox.Abstractions;

namespace FelixTool.SupperBox;

public interface IRunCommandLauncher
{
    void Run(string command, string workingDirectory, IReadOnlyDictionary<string, string> environment);
}

public sealed class RunCommandLauncher : IRunCommandLauncher
{
    public void Run(string command, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        Process.Start(CreateStartInfo(command, workingDirectory, environment));
    }

    internal static ProcessStartInfo CreateStartInfo(string command, string workingDirectory,
        IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            // /s removes the outer quotes while preserving quotes inside the command.
            Arguments = $"/d /s /k \"{command}\"",
            WorkingDirectory = workingDirectory,
            UseShellExecute = environment.Count == 0
        };
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }

        return startInfo;
    }
}

public sealed class RunCommand(IRunCommandLauncher launcher) :
    IOptionalConfigurableCommandPlugin, ICommandValueSuggestionProvider
{
    private sealed record ConfiguredCommand(string Command, string? WorkingDirectory,
        IReadOnlyDictionary<string, string> Environment);

    private IReadOnlyDictionary<string, ConfiguredCommand> _commands =
        new Dictionary<string, ConfiguredCommand>(StringComparer.OrdinalIgnoreCase);

    public string Name => "run";

    public string ConfigurationSectionName => "commands";

    public string Description => "在 CMD 窗口中运行配置的命令，执行后保留窗口";

    public IReadOnlyList<CommandParameter> Parameters { get; } =
    [
        new("target", CommandParameterType.String, "配置文件 commands 中的命令名称")
    ];

    public Task<CommandResult> ExecuteAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = (string)arguments["target"]!;
        if (!Volatile.Read(ref _commands).TryGetValue(target, out var settings))
        {
            throw new CommandInputException($"找不到命令目标“{target}”。请运行 sysconfig 进行配置。");
        }

        var workingDirectory = settings.WorkingDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(workingDirectory))
        {
            throw new CommandInputException($"命令目标“{target}”的工作目录不存在：{workingDirectory}");
        }

        launcher.Run(settings.Command, workingDirectory, settings.Environment);
        return Task.FromResult(CommandResult.Ok($"已在 CMD 窗口启动：{target}"));
    }

    public IReadOnlyList<CommandValueSuggestion> GetSuggestions(int parameterIndex, string query)
    {
        if (parameterIndex != 0)
        {
            return [];
        }

        return Volatile.Read(ref _commands)
            .Where(item => item.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Key.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(item => item.Key)
            .Select(item => new CommandValueSuggestion(item.Key, item.Value.Command))
            .ToList();
    }

    public void ApplyConfiguration(JsonElement configuration)
    {
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("commands 配置必须是包含命令目标的对象。");
        }

        var commands = new Dictionary<string, ConfiguredCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in configuration.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(property.Name)
                || property.Value.ValueKind != JsonValueKind.Object
                || !property.Value.TryGetProperty("command", out var command)
                || command.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(command.GetString()))
            {
                throw new InvalidDataException(
                    $"commands 中的目标“{property.Name}”必须包含非空 command 字符串，且目标名称不能为空。");
            }

            string? workingDirectory = null;
            if (property.Value.TryGetProperty("workingDir", out var directory))
            {
                if (directory.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(directory.GetString())
                    || !Path.IsPathFullyQualified(directory.GetString()!))
                {
                    throw new InvalidDataException(
                        $"命令目标“{property.Name}”的 workingDir 必须是非空绝对目录路径。");
                }

                workingDirectory = Path.GetFullPath(directory.GetString()!);
            }

            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (property.Value.TryGetProperty("env", out var env))
            {
                if (env.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException($"命令目标“{property.Name}”的 env 必须是环境变量键值对象。");
                }

                foreach (var variable in env.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(variable.Name) || variable.Name.IndexOfAny(['=', '\0']) >= 0
                        || variable.Value.ValueKind != JsonValueKind.String
                        || variable.Value.GetString() is not { } value || value.Contains('\0')
                        || !environment.TryAdd(variable.Name, value))
                    {
                        throw new InvalidDataException(
                            $"命令目标“{property.Name}”的 env 变量“{variable.Name}”名称无效、重复或值不是有效字符串。");
                    }
                }
            }

            if (!commands.TryAdd(property.Name, new(command.GetString()!, workingDirectory, environment)))
            {
                throw new InvalidDataException($"命令目标名称“{property.Name}”重复。");
            }
        }

        Volatile.Write(ref _commands, commands);
    }
}
