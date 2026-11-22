using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FelixTool.SupperBox.Abstractions;

namespace FelixTool.SupperBox;

public sealed class SystemConfiguration : IDisposable
{
    private const string SchemaFileName = "config.schema.json";
    private const string SchemaReference = @".\config.schema.json";
    private const string SnapshotFileName = "config.last-good.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly FileSystemWatcher _watcher;
    private readonly string _snapshotPath;
    private readonly object _reloadLock = new();
    private CancellationTokenSource? _reloadCancellation;
    private JsonElement _root;
    private IReadOnlyList<IConfigurableCommandPlugin> _plugins = [];
    private bool _rootLoadedFromFile;

    public SystemConfiguration(string? applicationDataDirectory = null)
    {
        var root = applicationDataDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var directory = Path.Combine(root, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, "config.json");
        _snapshotPath = Path.Combine(directory, SnapshotFileName);

        if (!File.Exists(FilePath))
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(CreateDefault(), SerializerOptions));
        }

        _root = LoadStartupRoot();
        EnsureSchemaReference();
        _watcher = new FileSystemWatcher(directory, Path.GetFileName(FilePath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        _watcher.Changed += ConfigurationChanged;
        _watcher.Created += ConfigurationChanged;
        _watcher.Renamed += ConfigurationChanged;
        _watcher.EnableRaisingEvents = true;
    }

    public string FilePath { get; }

    /// <summary>
    /// 启动时配置无法读取或应用时，说明失败原因以及实际使用的回退配置。
    /// </summary>
    public string? StartupWarning { get; private set; }

    public event EventHandler<ConfigurationReloadedEventArgs>? Reloaded;

    public void Bind(IEnumerable<ICommandPlugin> commands)
    {
        _plugins = commands.OfType<IConfigurableCommandPlugin>().ToList();

        var configurationError = TryApply(_root);
        if (configurationError is null)
        {
            SaveSnapshot();
            return;
        }

        if (TryReadSnapshot(out var snapshot) && TryApply(snapshot) is null)
        {
            _root = snapshot;
            StartupWarning =
                $"配置文件内容无法应用（{Describe(configurationError)}）。"
                + "已按上一次成功的配置快照启动，请运行 sysconfig 修正。";
            return;
        }

        var defaults = JsonSerializer.SerializeToElement(CreateDefault(), SerializerOptions);
        if (TryApply(defaults) is null)
        {
            _root = defaults;
            StartupWarning =
                $"配置文件内容无法应用（{Describe(configurationError)}），且没有可用的配置快照。"
                + "已按内置默认配置启动，请运行 sysconfig 修正。";
            return;
        }

        throw new InvalidDataException(
            $"配置文件内容无法应用（{Describe(configurationError)}），且无法回退到可用的配置。"
            + "请运行 sysconfig 修正配置文件。",
            configurationError);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        lock (_reloadLock)
        {
            _reloadCancellation?.Cancel();
            _reloadCancellation?.Dispose();
            _reloadCancellation = null;
        }
    }

    private void ConfigurationChanged(object sender, FileSystemEventArgs e)
    {
        CancellationTokenSource cancellation;
        lock (_reloadLock)
        {
            _reloadCancellation?.Cancel();
            _reloadCancellation?.Dispose();
            _reloadCancellation = cancellation = new CancellationTokenSource();
        }

        _ = ReloadAfterDelayAsync(cancellation.Token);
    }

    private async Task ReloadAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(250, cancellationToken);
            EnsureSchema();
            var root = ReadConfigurationFile();
            var applyError = TryApply(root);
            if (applyError is not null)
            {
                throw applyError;
            }

            _root = root;
            SaveSnapshot();
            Reloaded?.Invoke(this, new(true, $"已重新加载 {_plugins.Count} 个插件的配置。"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // Apply 可能只应用了一部分插件配置，恢复到上一次成功加载的内存状态。
            TryApply(_root);
            Reloaded?.Invoke(this, new(false,
                $"配置重新加载失败（{Describe(exception)}）。仍在使用上一次成功加载的配置，请运行 sysconfig 修正。"));
        }
    }

    private JsonElement LoadStartupRoot()
    {
        EnsureSchema();

        try
        {
            var root = ReadConfigurationFile();
            _rootLoadedFromFile = true;
            return root;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var failure = Describe(exception);
            if (TryReadSnapshot(out var snapshot))
            {
                StartupWarning =
                    $"配置文件读取失败（{failure}）。"
                    + "已按上一次成功的配置快照启动，请运行 sysconfig 修正。";
                return snapshot;
            }

            StartupWarning =
                $"配置文件读取失败（{failure}），且没有可用的配置快照。"
                + "已按内置默认配置启动，请运行 sysconfig 修正。";
            return JsonSerializer.SerializeToElement(CreateDefault(), SerializerOptions);
        }
    }

    private JsonElement ReadConfigurationFile()
    {
        using var stream = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("配置文件根节点必须是 JSON 对象。");
        }

        return document.RootElement.Clone();
    }

    private Exception? TryApply(JsonElement root)
    {
        try
        {
            Apply(root);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private bool TryReadSnapshot(out JsonElement snapshot)
    {
        snapshot = default;
        try
        {
            if (!File.Exists(_snapshotPath))
            {
                return false;
            }

            using var stream = File.Open(_snapshotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            snapshot = document.RootElement.Clone();
            return true;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            snapshot = default;
            return false;
        }
    }

    private void SaveSnapshot()
    {
        try
        {
            var temporaryPath = _snapshotPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_root, SerializerOptions));
            File.Move(temporaryPath, _snapshotPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 快照仅用于启动兜底，写入失败不应阻止程序运行。
        }
    }

    private static string Describe(Exception exception)
    {
        var baseException = exception.GetBaseException();
        if (baseException is JsonException json)
        {
            var line = json.LineNumber.GetValueOrDefault() + 1;
            var column = json.BytePositionInLine.GetValueOrDefault() + 1;
            return $"第 {line} 行第 {column} 个字符：{json.Message}";
        }

        return baseException.Message;
    }

    private void EnsureSchema()
    {
        var source = Path.Combine(AppContext.BaseDirectory, SchemaFileName);
        var destination = Path.Combine(Path.GetDirectoryName(FilePath)!, SchemaFileName);
        var sourceVersion = ReadSchemaVersion(source);
        if (sourceVersion == 0)
        {
            throw new InvalidDataException("程序附带的 JSON 架构必须包含正整数 x-schema-version。");
        }

        if (!File.Exists(destination) || ReadSchemaVersion(destination) < sourceVersion)
        {
            File.Copy(source, destination, overwrite: true);
        }
    }

    private static int ReadSchemaVersion(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"JSON 架构根节点必须是对象：{path}");
        }

        if (!document.RootElement.TryGetProperty("x-schema-version", out var version))
        {
            return 0;
        }

        if (version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var value)
            || value < 0)
        {
            throw new InvalidDataException($"JSON 架构 x-schema-version 必须是非负整数：{path}");
        }

        return value;
    }

    private void EnsureSchemaReference()
    {
        // 回退到快照或内置默认配置时，不能把回退内容写回用户的配置文件。
        if (!_rootLoadedFromFile)
        {
            return;
        }

        if (_root.TryGetProperty("$schema", out var reference)
            && reference.ValueKind == JsonValueKind.String
            && reference.GetString() == SchemaReference)
        {
            return;
        }

        var configuration = JsonNode.Parse(_root.GetRawText())!.AsObject();
        configuration.Remove("$schema");
        configuration.Insert(0, "$schema", SchemaReference);
        File.WriteAllText(FilePath, configuration.ToJsonString(SerializerOptions));
        _root = JsonSerializer.SerializeToElement(configuration, SerializerOptions);
    }

    private void Apply(JsonElement root)
    {
        foreach (var plugin in _plugins)
        {
            var section = root.EnumerateObject()
                .FirstOrDefault(property =>
                    property.Name.Equals(
                        plugin.ConfigurationSectionName,
                        StringComparison.OrdinalIgnoreCase));
            if (section.Value.ValueKind == JsonValueKind.Undefined)
            {
                if (plugin is IOptionalConfigurableCommandPlugin)
                {
                    continue;
                }

                throw new InvalidDataException(
                    $"配置中缺少插件“{plugin.Name}”对应的根属性“{plugin.ConfigurationSectionName}”。");
            }

            plugin.ApplyConfiguration(section.Value);
        }
    }

    private static object CreateDefault() => new
    {
        commands = new Dictionary<string, object>(),
        repositories = new
        {
            roots = new[] { RepositoryCatalog.DefaultRoot }
        },
        websearch = new
        {
            engine = new Dictionary<string, string>
            {
                ["bing"] = "https://www.bing.com/search?q={0}",
                ["google"] = "https://www.google.com/search?q={0}"
            }
        },
        quicktexts = new Dictionary<string, string>
        {
            ["translate"] = "Translate the following text into {0}: {1}"
        },
        pages = new Dictionary<string, string>
        {
            ["baidu"] = "https://www.baidu.com/"
        }
    };
}

public sealed class ConfigurationReloadedEventArgs(bool success, string message) : EventArgs
{
    public bool Success { get; } = success;

    public string Message { get; } = message;
}
