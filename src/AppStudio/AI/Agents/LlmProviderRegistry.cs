using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace AppBoxDesign.AI;

/// <summary>LLM提供者配置(OpenAI兼容端点)</summary>
internal sealed class LlmProviderConfig
{
    public string Name { get; set; } = "default";

    /// <summary>OpenAI兼容端点</summary>
    public string Url { get; set; } = "";

    public string ApiKey { get; set; } = "local";

    public string Model { get; set; } = "";
}

/// <summary>
/// 多提供者管理：按名创建并缓存IChatClient；兼持Agent绑定表(PM与每类ExpertKind各绑一个提供者名，缺省default)。
/// 提供者是Agent的配置维度，不再是任务字段；持久化providers.json，首次运行以环境变量
/// APPBOX_AI_URL/APPBOX_AI_KEY/APPBOX_AI_MODEL为种子(凭据不入库)。
/// </summary>
internal sealed class LlmProviderRegistry
{
    /// <summary>PM Agent在绑定表中的键</summary>
    public const string PmAgentKey = "PM";

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LlmProviderConfig> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IChatClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private string _defaultName = "default";

    /// <summary>测试接缝：L0无头测试注入桩IChatClient(按提供者名缓存复用)，非null时优先于OpenAI管道</summary>
    internal Func<string, IChatClient>? ChatClientFactory;

    public LlmProviderRegistry(string? filePath = null)
    {
        _filePath = filePath ?? DefaultFilePath;
        Load();
    }

    /// <summary>默认存储位置：%LocalAppData%\AppBox\AI\providers.json</summary>
    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppBox", "AI", "providers.json");

    /// <summary>
    /// 绑定变更通知(agentKey)：订阅方(ExpertAgentFactory/PM组装)据此重建对应Agent单例——
    /// 会话独立存储，重建不丢上下文。
    /// </summary>
    public event Action<string>? AgentBindingChanged;

    public void Register(LlmProviderConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Name))
            throw new ArgumentException("提供者名称不能为空", nameof(config));
        lock (_lock)
        {
            _providers[config.Name] = config;
            _clients.Remove(config.Name); //配置变更后缓存失效
            Save();
        }
    }

    public void SetDefault(string name)
    {
        lock (_lock)
        {
            if (!_providers.ContainsKey(name))
                throw new KeyNotFoundException($"未注册的LLM提供者: {name}");
            _defaultName = name;
            Save();
        }
    }

    public LlmProviderConfig Get(string name)
    {
        lock (_lock)
        {
            return _providers.TryGetValue(name, out var config)
                ? config
                : throw new KeyNotFoundException($"未注册的LLM提供者: {name}");
        }
    }

    public IReadOnlyList<LlmProviderConfig> List()
    {
        lock (_lock)
        {
            return [.. _providers.Values];
        }
    }

    /// <summary>当前默认提供者名(设置面板展示用)</summary>
    public string DefaultName
    {
        get
        {
            lock (_lock)
            {
                return _defaultName;
            }
        }
    }

    /// <summary>注销提供者：默认提供者与被绑定表引用者拒删(带原因抛错)</summary>
    public void Unregister(string name)
    {
        lock (_lock)
        {
            if (string.Equals(name, _defaultName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("默认提供者不可删除，请先将其他提供者设为默认");
            var users = _bindings
                .Where(kv => string.Equals(kv.Value, name, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key).ToList();
            if (users.Count > 0)
                throw new InvalidOperationException($"仍被绑定引用: {string.Join(", ", users)}");
            if (!_providers.Remove(name))
                throw new KeyNotFoundException("未注册的提供者: " + name);
            _clients.Remove(name);
            Save();
        }
    }

    /// <summary>null=默认提供者；按名缓存IChatClient实例</summary>
    public IChatClient GetChatClient(string? providerName)
    {
        lock (_lock)
        {
            var name = providerName ?? _defaultName;
            if (_clients.TryGetValue(name, out var cached))
                return cached;
            if (ChatClientFactory is { } clientFactory)
                return _clients[name] = clientFactory(name);
            if (!_providers.TryGetValue(name, out var config))
                throw new KeyNotFoundException($"未注册的LLM提供者: {name}");
            if (string.IsNullOrWhiteSpace(config.Url) || string.IsNullOrWhiteSpace(config.Model))
                throw new InvalidOperationException(
                    $"提供者[{name}]配置不完整(Url/Model为空)：请配置{Path.GetFileName(_filePath)}或环境变量APPBOX_AI_URL/APPBOX_AI_MODEL");

            //NetworkTimeout放宽至10分钟：SDK默认100秒对本地推理太紧——非流式运行须在超时内完成整段响应，
            //长生成或大上下文预填充易超时；且超时重试为原样重发同一请求，连续全超时会使整步异常转入待人工(Recovery)
            var openAIClient = new OpenAIClient(new ApiKeyCredential(config.ApiKey),
                new OpenAIClientOptions
                {
                    Endpoint = new Uri(config.Url),
                    NetworkTimeout = TimeSpan.FromMinutes(10),
                });
#pragma warning disable OPENAI001
#pragma warning disable MAAI001
            //store=false无状态模式：服务端不留存响应，适配器亦不再把响应ID回显为ConversationId。
            //否则MAF会把会话当作"服务端管历史"：摘除本地历史、每轮携带previous_response_id续链——
            //引擎侧响应存储一旦过期/淘汰/重启即永久404(previous_response_not_found)且会话无法自愈。
            //无状态模式每轮全量重放本地历史，天然免疫响应过期与提供者切换；
            //includeReasoningEncryptedContent保证推理项可参与无状态多轮(引擎不校验推理项ID，已实测)。
            var client = openAIClient.GetResponsesClient()
                .AsIChatClientWithStoredOutputDisabled(config.Model, includeReasoningEncryptedContent: true);
#pragma warning restore OPENAI001
#pragma warning restore MAAI001
            _clients[name] = client;
            return client;
        }
    }

    /// <summary>agentKey="PM"或ExpertKind名；写绑定表并通知重建对应Agent单例</summary>
    public void Bind(string agentKey, string providerName)
    {
        lock (_lock)
        {
            if (!_providers.ContainsKey(providerName))
                throw new KeyNotFoundException($"未注册的LLM提供者: {providerName}");
            _bindings[agentKey] = providerName;
            Save();
        }

        AgentBindingChanged?.Invoke(agentKey);
    }

    /// <summary>未显式绑定返回默认提供者名</summary>
    public string GetBinding(string agentKey)
    {
        lock (_lock)
        {
            return _bindings.TryGetValue(agentKey, out var name) ? name : _defaultName;
        }
    }

    private void Load()
    {
        if (File.Exists(_filePath))
        {
            var persisted = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(_filePath), SerializerOptions);
            if (persisted is not null)
            {
                foreach (var config in persisted.Providers)
                    _providers[config.Name] = config;
                foreach (var (key, name) in persisted.Bindings)
                    _bindings[key] = name;
                if (!string.IsNullOrWhiteSpace(persisted.Default) && _providers.ContainsKey(persisted.Default))
                    _defaultName = persisted.Default;
                return;
            }
        }

        //首次运行：环境变量种子(凭据不入库)
        _providers["default"] = new LlmProviderConfig
        {
            Name = "default",
            Url = Environment.GetEnvironmentVariable("APPBOX_AI_URL") ?? "",
            ApiKey = Environment.GetEnvironmentVariable("APPBOX_AI_KEY") ?? "local",
            Model = Environment.GetEnvironmentVariable("APPBOX_AI_MODEL") ?? "",
        };
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var state = new PersistedState
        {
            Default = _defaultName,
            Providers = [.. _providers.Values],
            Bindings = new Dictionary<string, string>(_bindings),
        };
        var tmpPath = _filePath + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(state, SerializerOptions));
        File.Move(tmpPath, _filePath, true);
    }

    private sealed class PersistedState
    {
        public string Default { get; set; } = "default";
        public List<LlmProviderConfig> Providers { get; set; } = [];
        public Dictionary<string, string> Bindings { get; set; } = [];
    }
}