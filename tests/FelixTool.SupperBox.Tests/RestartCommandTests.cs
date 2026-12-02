using System.Diagnostics;
using System.IO;
using System.Text;

namespace FelixTool.SupperBox.Tests;

public sealed class RestartCommandTests
{
    [Fact]
    public async Task Execute_RequestsRestart()
    {
        var called = false;
        var command = new RestartCommand(() => called = true);

        var result = await command.ExecuteAsync(new Dictionary<string, object?>(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(called);
    }

    [Fact]
    public async Task Execute_WhenCancelled_DoesNotRequestRestart()
    {
        var called = false;
        var command = new RestartCommand(() => called = true);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            command.ExecuteAsync(new Dictionary<string, object?>(), new CancellationToken(true)));
        Assert.False(called);
    }

    [Fact]
    public async Task RestartHelper_WaitsForOldProcessBeforeLaunchingReplacement()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"SupperBoxRestart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var oldProcess = Process.Start(new ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 3\"",
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            var script = "[System.IO.File]::WriteAllText('result.txt', 'restarted')";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var helper = Process.Start(RestartCommand.CreateStartInfo(
                oldProcess.Id, "powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], directory))!;

            await Task.Delay(500);
            Assert.False(File.Exists(Path.Combine(directory, "result.txt")));
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, helper.ExitCode);
            var result = Path.Combine(directory, "result.txt");
            for (var i = 0; i < 50 && !File.Exists(result); i++)
            {
                await Task.Delay(100);
            }
            Assert.Equal("restarted", File.ReadAllText(result));
            Assert.True(oldProcess.HasExited);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
