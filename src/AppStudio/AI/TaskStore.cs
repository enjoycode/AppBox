using System.Text.Json;
using System.Text.Json.Serialization;
using AppBoxCore;

namespace AppBoxDesign.AI;

/// <summary>任务持久化与查询，变更通知看板UI</summary>
internal interface ITaskStore
{
    /// <summary>任何Upsert/Delete后触发，UI据此刷新看板(可能来自后台线程，订阅方自行编组回UI线程)</summary>
    event Action<AITask>? Changed;

    Task<AITask?> GetAsync(Guid id, CancellationToken ct = default);

    Task<IList<AITask>> QueryAsync(AITaskStatus? status = null, int? appId = null, CancellationToken ct = default);

    Task UpsertAsync(AITask task, CancellationToken ct = default);

    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}

/// <summary>v1实现：本地tasks.json，整体加载、整体写回，SemaphoreSlim防并发写；不依赖AppBox存储</summary>
internal sealed class JsonTaskStore : ITaskStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(), new ModelIdJsonConverter() },
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<AITask>? _tasks;

    public JsonTaskStore(string? filePath = null) => _filePath = filePath ?? DefaultFilePath;

    /// <summary>默认存储位置：%LocalAppData%\AppBox\AI\tasks.json</summary>
    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppBox", "AI", "tasks.json");

    public event Action<AITask>? Changed;

    public async Task<AITask?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            return _tasks!.FirstOrDefault(t => t.Id == id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IList<AITask>> QueryAsync(AITaskStatus? status = null, int? appId = null,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            return _tasks!
                .Where(t => (status is null || t.Status == status) && (appId is null || t.AppId == appId))
                .OrderBy(t => t.CreatedAt)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertAsync(AITask task, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            task.UpdatedAt = DateTime.Now;
            var index = _tasks!.FindIndex(t => t.Id == task.Id);
            if (index >= 0)
                _tasks[index] = task;
            else
                _tasks.Add(task);
            await SaveAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(task);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        AITask? removed = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var index = _tasks!.FindIndex(t => t.Id == id);
            if (index < 0)
                return false;
            removed = _tasks[index];
            _tasks.RemoveAt(index);
            await SaveAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(removed!);
        return true;
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_tasks is not null)
            return;
        if (File.Exists(_filePath))
        {
            await using var stream = File.OpenRead(_filePath);
            _tasks = await JsonSerializer.DeserializeAsync<List<AITask>>(stream, SerializerOptions, ct)
                     .ConfigureAwait(false) ?? [];
        }
        else
        {
            _tasks = [];
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var tmpPath = _filePath + ".tmp";
        await using (var stream = File.Create(tmpPath))
        {
            await JsonSerializer.SerializeAsync(stream, _tasks, SerializerOptions, ct).ConfigureAwait(false);
        }

        File.Move(tmpPath, _filePath, true); //先写临时再原子替换，防写一半损坏
    }

    /// <summary>ModelId为long编码的只读结构(无公开可写成员)，以数值形式持久化</summary>
    private sealed class ModelIdJsonConverter : JsonConverter<ModelId>
    {
        public override ModelId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetInt64();

        public override void Write(Utf8JsonWriter writer, ModelId value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value.Value);
    }
}
