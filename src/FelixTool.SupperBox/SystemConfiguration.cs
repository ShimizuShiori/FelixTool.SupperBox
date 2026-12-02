using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FelixTool.SupperBox.Abstractions;

namespace FelixTool.SupperBox;

public sealed partial class SystemConfiguration : IDisposable
{
    private const string SchemaFileName = "config.schema.json";
    private const string SchemaReference = @".\config.schema.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly FileSystemWatcher _watcher;
    private readonly object _reloadLock = new();
    private CancellationTokenSource? _reloadCancellation;
    private JsonElement _root;
    private readonly string[]? _environments;
    private IReadOnlyList<IConfigurableCommandPlugin> _plugins = [];

    public SystemConfiguration(string? applicationDataDirectory = null)
    {
        var root = applicationDataDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var directory = Path.Combine(root, "FelixTool.SupperBox");
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, "config.json");

        if (!File.Exists(FilePath))
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(CreateDefault(), SerializerOptions));
        }

        _root = LoadFile();
        _environments = GetEnvironmentNames(_root);
        SelectEnvironment(_root);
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

    public event EventHandler<ConfigurationReloadedEventArgs>? Reloaded;

    public void Bind(IEnumerable<ICommandPlugin> commands)
    {
        _plugins = commands.OfType<IConfigurableCommandPlugin>().ToList();
        Apply(_root);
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
            var root = LoadFile();
            var requestedEnvironments = GetEnvironmentNames(root);
            if (_environments is not null || requestedEnvironments is null)
            {
                Apply(root);
                _root = root;
            }
            var sameEnvironments = _environments is null
                ? requestedEnvironments is null
                : requestedEnvironments is not null && _environments.SequenceEqual(requestedEnvironments);
            var message = sameEnvironments
                ? $"已重新加载 {_plugins.Count} 个插件的配置。"
                : _environments is null
                    ? "配置格式已更改；当前配置保持不变，切换环境需要执行 restart 重启程序。"
                    : "use 已更改；当前环境的配置已重新加载，切换环境需要执行 restart 重启程序。";
            Reloaded?.Invoke(this, new(true, message));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Reloaded?.Invoke(this, new(false, $"配置重新加载失败：{exception.GetBaseException().Message}"));
        }
    }

    private JsonElement LoadFile()
    {
        EnsureSchema();
        using var stream = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("配置文件根节点必须是 JSON 对象。");
        }

        return document.RootElement.Clone();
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
        var selected = SelectEnvironment(root);
        var variables = ReadVariables(selected);
        var resolved = ResolveVariables(selected, variables);
        foreach (var plugin in _plugins)
        {
            var section = resolved.EnumerateObject()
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

    private static string[]? GetEnvironmentNames(JsonElement root)
    {
        if (!root.TryGetProperty("use", out var use))
        {
            return null;
        }

        if (use.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(use.GetString()))
        {
            return [use.GetString()!];
        }

        if (use.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var item in use.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new InvalidDataException("use 数组中的每一项必须是非空环境名称。");
                }

                names.Add(item.GetString()!);
            }

            if (names.Count > 0)
            {
                return names.ToArray();
            }
        }

        throw new InvalidDataException("use 必须是非空环境名称或非空环境名称数组。");
    }

    private JsonElement SelectEnvironment(JsonElement root)
    {
        if (_environments is null)
        {
            return root;
        }

        var merged = new JsonObject();
        foreach (var name in _environments)
        {
            if (!root.TryGetProperty(name, out var environment)
                || environment.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"当前环境“{name}”不存在或不是对象；切换环境需要重启程序。");
            }

            if (_environments.Length == 1)
            {
                return environment;
            }

            MergeObjects(merged, JsonNode.Parse(environment.GetRawText())!.AsObject(), isRoot: true);
        }

        return JsonSerializer.SerializeToElement(merged);
    }

    private static void MergeObjects(JsonObject target, JsonObject source, bool isRoot = false)
    {
        foreach (var property in source)
        {
            var key = isRoot
                ? target.Select(item => item.Key).FirstOrDefault(name =>
                    name.Equals(property.Key, StringComparison.OrdinalIgnoreCase)) ?? property.Key
                : property.Key;
            if (target[key] is JsonObject existing && property.Value is JsonObject incoming)
            {
                MergeObjects(existing, incoming);
            }
            else
            {
                target[key] = property.Value?.DeepClone();
            }
        }
    }

    private static Dictionary<string, string> ReadVariables(JsonElement environment)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!environment.TryGetProperty("vars", out var vars))
        {
            return variables;
        }

        if (vars.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("vars 必须是包含字符串变量的对象。");
        }

        foreach (var variable in vars.EnumerateObject())
        {
            if (!VariableNameRegex().IsMatch(variable.Name)
                || variable.Value.ValueKind != JsonValueKind.String
                || !variables.TryAdd(variable.Name, variable.Value.GetString()!))
            {
                throw new InvalidDataException($"变量“{variable.Name}”名称无效、重复或值不是字符串。");
            }
        }

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolving = new HashSet<string>(StringComparer.Ordinal);
        string Resolve(string name)
        {
            if (resolved.TryGetValue(name, out var value))
            {
                return value;
            }

            if (!resolving.Add(name))
            {
                throw new InvalidDataException($"变量“{name}”存在循环引用。");
            }

            value = VariableReferenceRegex().Replace(variables[name], match =>
                variables.ContainsKey(match.Groups[1].Value) ? Resolve(match.Groups[1].Value) : match.Value);
            resolving.Remove(name);
            resolved.Add(name, value);
            return value;
        }

        foreach (var name in variables.Keys)
        {
            Resolve(name);
        }

        return resolved;
    }

    private static JsonElement ResolveVariables(JsonElement element, IReadOnlyDictionary<string, string> variables)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteResolved(writer, element, variables);
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteResolved(Utf8JsonWriter writer, JsonElement element, IReadOnlyDictionary<string, string> variables)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteResolved(writer, property.Value, variables);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteResolved(writer, item, variables);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(VariableReferenceRegex().Replace(element.GetString()!, match =>
                    variables.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex VariableNameRegex();

    [GeneratedRegex(@"\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex VariableReferenceRegex();

    private static object CreateDefault() => new
    {
        use = "default",
        @default = CreateDefaultEnvironment()
    };

    private static object CreateDefaultEnvironment() => new
    {
        vars = new Dictionary<string, string>(),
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
