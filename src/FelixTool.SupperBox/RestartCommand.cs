using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FelixTool.SupperBox.Abstractions;

namespace FelixTool.SupperBox;

public sealed class RestartCommand(Action restart) : ICommandPlugin
{
    public string Name => "restart";
    public string Description => "重启 SupperBox，应用所选环境";
    public IReadOnlyList<CommandParameter> Parameters => [];

    public Task<CommandResult> ExecuteAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        restart();
        return Task.FromResult(CommandResult.Ok("正在重启 SupperBox。"));
    }

    internal static ProcessStartInfo CreateStartInfo()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前程序路径。");
        var commandLine = Environment.GetCommandLineArgs();
        var arguments = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? commandLine
            : commandLine.Skip(1);
        return CreateStartInfo(Environment.ProcessId, executable, arguments, Environment.CurrentDirectory);
    }

    internal static ProcessStartInfo CreateStartInfo(
        int processId, string executable, IEnumerable<string> arguments, string workingDirectory)
    {
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
        var commandLineArguments = string.Join(" ", arguments.Select(argument =>
            "\"" + Regex.Replace(argument, @"(\\*)(""|$)", match =>
                new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Value == "\"" ? 1 : 0))
                + match.Groups[2].Value) + "\""));
        var script = $$"""
            try {
                Wait-Process -Id {{processId}} -ErrorAction SilentlyContinue
                $info = [System.Diagnostics.ProcessStartInfo]::new()
                $info.FileName = {{Literal(executable)}}
                $info.WorkingDirectory = {{Literal(workingDirectory)}}
                $info.Arguments = {{Literal(commandLineArguments)}}
                [System.Diagnostics.Process]::Start($info) | Out-Null
            } catch {
                Add-Type -AssemblyName System.Windows.Forms
                [System.Windows.Forms.MessageBox]::Show("SupperBox 重启失败：$($_.Exception.Message)", "SupperBox") | Out-Null
            }
            """;
        var startInfo = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return startInfo;
    }
}
