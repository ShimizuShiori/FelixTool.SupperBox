# FelixTool.SupperBox

一个常驻 Windows 托盘的命令启动器。按 `Ctrl+F1` 打开输入框，输入
`command arg1 arg2 ...` 后按 Enter 执行插件命令。

## AI 开发约定

> **给 AI：每次修改完本项目后都必须运行根目录的 `.\build.ps1`。只有该脚本成功完成，
> 才能认为修改已完成。不要只运行 `dotnet build` 代替此步骤。**

该脚本会停止正在运行的 SupperBox，以 Release 配置将程序发布到
`C:\Tools\FelixTool.SupperBox`，写入当前用户的 Windows `Run` 注册表项以启用登录后
自启动，最后重新启动发布后的程序。该方式不需要管理员权限。

## 运行

```powershell
dotnet run --project .\src\FelixTool.SupperBox
```

程序启动后隐藏到托盘。双击托盘图标也可打开；右键图标可退出。

内置示例：

```text
websearch google "SupperBox launcher"
quicktext translate Chinese "Hello world"
openpage baidu
run foo
openrepo code MyRepository
openrepo cmd MyRepository
openrepo copilot MyRepository
openrepo exp MyRepository
openrepo everything MyRepository
openrepo remote MyRepository
opensln C:\git\MyRepository\src
format wi branch "WI01151449 - Web Billing - [SYS] Enable Billing Authentication"
sysconfig
restart
```

输入命令名时会显示匹配命令、参数类型和用途。在输入框中按 `↑` / `↓` 可选择提示，
选中项会高亮并自动滚动到可见区域；按 `Tab` 补全，按 `Enter` 执行输入框中的命令。
参数可用单引号或双引号包裹；
反斜杠路径（如 `C:\Temp\a.txt`）会被原样保留。

`sysconfig` 会打开 `%APPDATA%\FelixTool.SupperBox\config.json`。其中
`websearch.engine` 定义搜索引擎名称和 URL 格式，`{0}`、`{1}` 等零基占位符按顺序对应
`websearch <engine> <kw1> <kw2> ...` 的关键词，并会在打开浏览器前进行 URL 编码。
保存配置后程序会自动重新加载；输入 `websearch ` 时可用方向键选择 engine，并按
Tab 补全。

新配置使用 `use` 指定启动时使用的环境：既可以是单个名称，也可以是非空名称数组。
数组从左到右合并环境，对象递归合并，其他值（包括数组和 null）由后面的环境整体替换；
插件配置节名称不区分大小写，节内 JSON 属性名区分大小写。各层可以只提供部分配置，
合并完成后再校验并展开变量。
修改 `use`（包括数组顺序）后需执行 `restart` 重启程序才会切换组合；重启前仍按原有
顺序热重载原组合，且需保留其中所有环境。`restart` 等待旧进程退出后再启动程序。
旧的根级配置仍可使用，无需迁移；
从旧格式改为多环境格式也需要重启。DLL 插件仍只在程序启动时从 `Plugins` 目录加载。

例如以下配置继承公共命令，并使用工作环境中的变量覆盖公共路径：

```json
{
  "use": ["common", "work"],
  "common": {
    "vars": { "repoRoot": "C:\\git" },
    "commands": {
      "foo": { "workingDir": "{repoRoot}\\foo", "command": "npm run dev" }
    }
  },
  "work": {
    "vars": { "repoRoot": "D:\\work" },
    "commands": {
      "foo": { "command": "npm run start" }
    }
  }
}
```

每个环境可用 `vars` 定义字符串变量，变量名区分大小写，必须以 ASCII 字母或 `_`
开头，后续只允许 ASCII 字母、数字和 `_`。配置中的字符串值（包括数组及外部插件
配置）可用 `{name}` 引用变量，变量值也可引用其他变量；循环引用会报错。
未定义的引用原样保留，因此 `{0}` 等命令参数占位符不受影响。属性名称不会替换，
变量展开只在内存中进行，不会改写配置文件。旧格式也可在根级使用 `vars`。

配置文件通过 `$schema` 的 `.\config.schema.json` 相对路径引用同目录的架构文件，支持编辑器校验、字段说明和
自动补全。架构源文件位于 `src\FelixTool.SupperBox\config.schema.json`，纳入代码托管并
随程序发布。每次加载配置（包括热重载）时，如果用户目录中的架构文件不存在，或其
`x-schema-version` 小于随程序发布的版本，就自动复制更新；没有版本字段的架构按旧版
处理，同版本或更高版本不会覆盖。修改架构时应递增这个正整数版本。
程序启动时会为新旧配置自动添加或更新 `$schema` 引用，保留其他配置内容。
自动写入配置时保留可读的汉字和符号，只对 JSON 必需的引号、反斜杠和控制字符转义。
架构允许额外根属性，兼容外部插件配置；架构或复制错误会通过现有错误机制报告。

程序每次成功加载并应用配置后，都会在配置文件旁写入 `config.last-good.json`，
保存最后一次成功启动的状态。如果 `config.json` 在启动时存在 JSON 语法错误，或内容
无法被插件应用，程序不会直接退出：它先尝试按最后一次成功的快照启动，没有快照时
按内置默认配置启动，并通过托盘通知和输入框下方的错误提示说明出错位置（JSON 语法
错误会给出行列号），提示运行 `sysconfig` 修正。此时不会把回退内容写回
`config.json`，用户的原始文件保持不变。热重载失败时同样保留上一次成功加载的配置，
并在提示中说明原因。

`quicktext <type> <arg0> <arg1> ...` 从配置文件的 `quicktexts` section 读取快捷文本，
值支持字符串或字符串数组；数组每项代表一行，以换行符拼接，空字符串可用于分段。
文本按序替换 `{0}`、`{1}` 等占位符。未提供对应参数的占位符会原样保留。生成结果会
显示在可复用的 Output Box 中，并在显示时自动复制到剪贴板；也可手动复制、关闭，
窗口在显示五分钟后会自动关闭。输入 `quicktext ` 时可用方向键选择 type，并按 Tab 补全。
已有配置需要将根属性 `prompts` 重命名为 `quicktexts`，旧配置节不再读取。

`openpage <pageName>` 使用系统 ShellExecute 打开配置文件 `pages` section 中对应的地址。
地址不再限制为 HTTP/HTTPS，任何带协议名的 URI 都可以，例如
`microsoft-edge:https://www.bing.com/`、`mailto:` 或 `file:///C:/Temp/page.html`；
没有协议名的地址（如 `www.baidu.com`）会被拒绝。输入 `openpage ` 时可用方向键选择
页面名称，并按 Tab 补全。

`run <target>` 从配置文件 `commands` section 读取对应目标的 `command`，
在新 CMD 窗口中执行，执行结束后保留窗口以查看输出。命令按 CMD 语法解释，支持
`npm run ...`、`dotnet test ...`、引号、管道以及 `&&` 等，不会额外拆分参数。
可选的 `workingDir` 必须是绝对目录路径，省略时使用当前用户目录
（如 `C:\Users\CurrentUser`）。目标或工作目录不存在时会报错。
每个目标还可通过 `env` 传入多对字符串环境变量，例如：

```json
{
  "vars": { "repoRoot": "D:\\work" },
  "commands": {
    "dev": {
      "command": "echo %APP_MODE% & echo %PROJECT_ROOT%",
      "env": { "APP_MODE": "development", "PROJECT_ROOT": "{repoRoot}\\foo" }
    }
  }
}
```

`run dev` 启动的 CMD 及其子进程会继承原环境，并覆盖 `env` 中的同名变量；
其他目标和 SupperBox 自身不受影响。`{repoRoot}` 在加载配置时展开，`%PROJECT_ROOT%` 由 CMD 在运行时读取。
目标名称不区分大小写，支持 Tab 补全和配置热重载。仅配置可信命令，命令会以当前
用户权限执行。旧配置无需添加 `commands` 节即可启动，新配置默认包含空对象。

`openrepo <runner> <repoName>` 使用指定程序打开
配置文件 `repositories.roots` 中各个仓库根目录下的同名一级目录。`runner` 可选 `code`（VS Code）、
`cmd`（命令提示符）、`copilot`（在仓库目录直接启动 Copilot）、`exp`（文件资源
管理器）、`everything`（在 Everything 中搜索仓库目录及其子目录）或
`remote`（使用默认浏览器打开仓库的远端地址）。
`everything` 会打开独立搜索窗口，预置目录搜索条件，用户可继续在搜索框中追加文件名、
扩展名等条件；本次搜索会关闭正则表达式模式，以正确解释目录路径。
SupperBox 运行期间，新建的搜索窗口会在打开 5 分钟后自动关闭（继续输入不会重置计时），
只关闭本次创建的窗口，不退出 Everything，也不影响其他搜索窗口。可以提前手动关闭；
如果无法识别窗口或没有关闭权限，会显示错误提示。
需要安装 Everything；优先查找 `Program Files` 和 `Program Files (x86)` 下的标准安装目录，
其他安装方式需确保 `Everything.exe` 可通过 PATH 或 Windows 应用路径找到。
runner 和仓库名称均支持 Tab 补全；仓库名称不存在时不会执行任何操作。
`remote` 需要 Git 已加入 PATH，通过 Git 读取当前远端配置，不使用 `FETCH_HEAD`。
优先使用 `origin`；没有 `origin` 时使用唯一的 remote，多个则显示选择窗口。
对 HTTP/HTTPS、SSH（包括 `git@host:owner/repo.git`）和 Git 协议地址按通用规则生成链接：
保留 HTTP/HTTPS 协议及端口，其他协议转为 HTTPS 并去掉 Git/SSH 端口，
移除末尾的 `.git`、认证信息、查询参数和片段。
这是 best effort 转换，不验证网页存在，也没有平台专用规则；Git 工作区根目录无效、
没有 remote、地址为本地路径或无法转换时会报错。浏览器中的访问失败由浏览器显示。
`openrepo` 和 `newwibranch` 共用此配置，保存后自动刷新。不同根目录下存在同名仓库时，
会显示选择窗口，列出完整路径；取消选择不会打开仓库或创建分支。补全列表中的同名仓库
只显示一次。目录无需包含 `.git`，不会递归搜索；不存在的根目录会跳过。
`roots` 必须是绝对路径数组，空数组表示不搜索任何仓库。旧配置没有 `repositories`
节时仍使用 `C:\git\GitHub\WiseTechGlobal`，新配置默认包含该路径。

`opensln <filepath>` 从指定文件或目录开始，逐级向上查找当前目录中的 `.sln` 和
`.slnx` 文件。只找到一个时直接打开；找到多个时显示通用选择窗口。程序通过 Visual
Studio Installer 附带的 `vswhere.exe` 查找最新的 Visual Studio（包含 Preview），
也支持通过 `VSINSTALLDIR` 环境变量定位。

`guid <strategy> [value]` 按策略生成 GUID，结果显示在 Output Box 并自动复制。
输出统一为大写。内置策略：`random`（随机 GUID）、`seq <number>`（把十进制数字转为
十六进制并右对齐写入，如 `guid seq 10` 得到 `00000000-0000-0000-0000-00000000000A`，
超过 128 位会报错）、`repeat <hex>`（用单个十六进制字符 0-F 填满，如 `guid repeat 1`）。
新增策略只需实现 `IGuidStrategy` 并加入 `GuidCommand` 的默认策略列表。

`format <sourcetype> <targettype> <content...>` 转换文本，结果显示在 Output Box 并自动
复制到剪贴板。源类型和目标类型不区分大小写，均支持 Tab 补全，目标类型只提示当前
源类型支持的转换。新增转换只需实现 `IFormatHandler`，声明 `SourceType`、`TargetType`
和处理逻辑，再加入 `FormatCommand` 的默认处理器列表；同一源/目标组合不可重复。

当前支持 `format wi branch`：输入 `WI编号 - 标题` 文本，或完整的 HTTP/HTTPS
Markdown 链接（只读取链接文本，支持标题中的嵌套方括号，不访问链接）。
保留工作项编号，以 `FLF/` 为前缀，并在编号和标题之间添加 `_`；标题只保留
Unicode 字母和数字，移除空格和其他符号。整个分支名最多 100 个 UTF-8 字节，
超长时只截断标题，保留完整编号且不切断 Unicode 字符；编号过长、标题不含
字母或数字或输入格式无效时会报错。例如上述命令输出：
`FLF/WI01151449_WebBillingSYSEnableBillingAuthentication`。
含引号的内容应使用另一种引号包裹或转义。此命令仅生成文本，不创建 Git 分支，
也不改变 `newwibranch` 的现有命名行为。

所选环境内的属性名默认对应同名命令插件（不区分大小写），插件也可显式指定其他
section 名。实现
`IConfigurableCommandPlugin` 的插件会在启动和配置热重载时收到其专属 JSON 节点，
因此新增插件配置无需修改宿主的配置结构。

```json
{
  "$schema": ".\\config.schema.json",
  "use": "default",
  "default": {
    "vars": {
      "repos": "C:\\git\\GitHub\\WiseTechGlobal"
    },
    "commands": {
      "foo": {
        "workingDir": "{repos}\\MyApp",
        "command": "npm run dev"
      },
      "hello": {
        "command": "echo Hello"
      }
    },
    "repositories": {
      "roots": [
        "{repos}",
        "C:\\FelixProjects"
      ]
    },
    "websearch": {
      "engine": {
        "foo": "https://www.foo.com?q={0}&type={1}&dd={2}"
      }
    },
    "quicktexts": {
      "translate": "Translate the following text into {0}: {1}",
      "review": [
        "Review the following code:",
        "",
        "{0}"
      ]
    },
    "pages": {
      "baidu": "https://www.baidu.com/",
      "edge": "microsoft-edge:https://www.bing.com/"
    }
  }
}
```

## 编写插件

1. 新建目标框架为 `net10.0` 的类库。
2. 引用 `src\FelixTool.SupperBox.Abstractions`。
3. 创建具有公开无参构造函数的 `ICommandPlugin` 实现。
4. 编译后将插件 DLL 及其私有依赖复制到主程序输出目录的 `Plugins` 文件夹。
5. 重启 SupperBox。单个插件加载或执行失败时，错误会显示在输入框下方，不会导致程序退出。

```csharp
public sealed class HelloCommand : ICommandPlugin
{
    public string Name => "hello";
    public string Description => "问候指定用户";
    public IReadOnlyList<CommandParameter> Parameters { get; } =
    [
        new("name", CommandParameterType.String, "用户名称")
    ];

    public Task<CommandResult> ExecuteAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(CommandResult.Ok($"Hello, {arguments["name"]}!"));
    }
}
```

命令名不区分大小写，且必须唯一。宿主会完成参数数量检查以及文本、整数、数字、
布尔值的类型转换；插件只需实现业务逻辑并返回 `CommandResult`。

插件需要用户从多个条目中选择一个时，可额外实现 `IPluginContextAware`。宿主会在
加载插件后注入 `IPluginContext`，插件调用 `context.ItemSelection.SelectAsync(...)`
即可复用统一的选择窗口；用户按 Esc 取消时会抛出 `OperationCanceledException`。
插件也可调用 `context.Output.ShowAsync(...)`，通过统一的 Output Box 展示并复制文本。

```csharp
public sealed class ChooseCommand : ICommandPlugin, IPluginContextAware
{
    private IPluginContext? _context;

    public void Initialize(IPluginContext context) => _context = context;

    // 在 ExecuteAsync 中：
    // var selected = await _context!.ItemSelection.SelectAsync(
    //     "选择条目",
    //     values.Select(value => new SelectionItem<string>(value, value)).ToList(),
    //     cancellationToken);
}
```
