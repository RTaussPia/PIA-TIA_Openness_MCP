using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TiaAssist;

public sealed record Project(Guid Id, string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed record Chat(Guid Id, Guid ProjectId, string Title, DateTimeOffset Updated, DateTimeOffset? TrashedAt = null)
{
    public const string NewTitle = "New chat";
    public static bool IsUntitled(string title) => title is NewTitle or "Neuer Chat";
}
public sealed record Step(string Name, string Request, string Response, long DurationMs, bool Failed = false, ModelUsage? Usage = null);
public sealed record Turn(Guid Id, string Question, string Answer, List<Step> Steps, bool Compacted = false,
    string? WaitingForProjectPath = null, string[]? KnowledgeDocuments = null);
public sealed record ContextSummary(string Text, int Through);
public sealed record Settings(string ApiUrl = "https://api.openai.com/v1", string Model = "",
    string TokenEnvironmentVariable = "", int ContextTokens = 32000, string UiLanguage = "de",
    string ApiMode = "auto", string ReasoningEffort = "", int ToolRoundLimit = 0);
internal sealed record SavedToken(string Endpoint, string Token);
internal sealed class Workspace
{
    public List<Project> Projects { get; set; } = [];
    public List<Chat> Chats { get; set; } = [];
    public Dictionary<Guid, List<Turn>> Turns { get; set; } = [];
    public Dictionary<Guid, ContextSummary> Summaries { get; set; } = [];
}

public sealed class LocalData
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string profile;
    private string pointer => Path.Combine(profile, "location.txt");
    private string secret => Path.Combine(profile, "token.bin");
    private string settingsFile => Path.Combine(Folder, "settings.json");
    private readonly object sync = new();
    public string Folder { get; private set; }

    public LocalData(string? profileOverride = null)
    {
        profile = profileOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIA Assist");
        Directory.CreateDirectory(profile);
        Folder = File.Exists(pointer) ? Path.GetFullPath(File.ReadAllText(pointer).Trim()) : profile;
        Initialize();
    }

    private void Initialize()
    {
        Directory.CreateDirectory(Folder);
        if (!File.Exists(settingsFile)) Write(settingsFile, JsonSerializer.Serialize(new Settings(), Json));
        using var database = new StateDatabase(Folder);
    }

    internal T Read<T>(Func<Workspace, T> operation) => Access(operation, false);
    internal T Change<T>(Func<Workspace, T> operation) => Access(operation, true);

    private T Access<T>(Func<Workspace, T> operation, bool save)
    {
        lock (sync)
        {
            using var database = new StateDatabase(Folder);
            Workspace workspace = database.Load();
            T value = operation(workspace);
            if (save) database.Save(workspace);
            return value;
        }
    }

    public Settings ReadSettings()
    {
        lock (sync)
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile), Json)
                ?? throw new InvalidOperationException("The settings file is empty.");
            Validate(settings);
            return settings;
        }
    }

    public bool HasToken(Settings settings) => !string.IsNullOrWhiteSpace(Token(settings));

    public string ReadLanguage()
    {
        lock (sync)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(settingsFile));
                return Mcp.String(Mcp.Value(document.RootElement, "uiLanguage")) == "en" ? "en" : "de";
            }
            catch (JsonException) { return "de"; }
        }
    }

    public string SaveLanguage(string language)
    {
        if (language is not ("de" or "en")) throw new InvalidOperationException("Select German or English.");
        lock (sync)
        {
            var document = JsonNode.Parse(File.ReadAllText(settingsFile)) as JsonObject
                ?? throw new InvalidOperationException("The settings file must contain a JSON object.");
            var existing = document.Select(property => property.Key)
                .FirstOrDefault(name => string.Equals(name, "uiLanguage", StringComparison.OrdinalIgnoreCase));
            if (existing != null && existing != "uiLanguage") document.Remove(existing);
            document["uiLanguage"] = language;
            Write(settingsFile, document.ToJsonString(Json));
            return language;
        }
    }

    public string? Token(Settings settings)
    {
        lock (sync)
        {
            if (!string.IsNullOrWhiteSpace(settings.TokenEnvironmentVariable))
                return Environment.GetEnvironmentVariable(settings.TokenEnvironmentVariable, EnvironmentVariableTarget.User)
                    ?? Environment.GetEnvironmentVariable(settings.TokenEnvironmentVariable);
            if (!File.Exists(secret)) return null;
            string value = Encoding.UTF8.GetString(WindowsIntegration.Protect(File.ReadAllBytes(secret), decrypt: true));
            SavedToken? token = JsonSerializer.Deserialize<SavedToken>(value, Json);
            return string.Equals(token?.Endpoint, Endpoint(settings).AbsoluteUri, StringComparison.Ordinal) ? token?.Token : null;
        }
    }

    public void SaveSettings(Settings settings, string? token, bool removeToken)
    {
        Validate(settings);
        lock (sync)
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new SavedToken(Endpoint(settings).AbsoluteUri, token.Trim()), Json);
                Write(secret, WindowsIntegration.Protect(payload, decrypt: false));
            }
            else if (removeToken) File.Delete(secret);
            Write(settingsFile, JsonSerializer.Serialize(settings with { UiLanguage = ReadLanguage() }, Json));
        }
    }

    public Settings SaveModel(string model, string reasoningEffort)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl))
            throw new InvalidOperationException("Select a model from the API model list.");
        lock (sync)
        {
            var settings = ReadSettings() with { Model = model.Trim(), ReasoningEffort = reasoningEffort };
            Validate(settings);
            Write(settingsFile, JsonSerializer.Serialize(settings, Json));
            return settings;
        }
    }

    public void MoveTo(string selected)
    {
        string target = Path.GetFullPath(selected);
        lock (sync)
        {
            if (string.Equals(target, Folder, StringComparison.OrdinalIgnoreCase)) return;
            string targetDb = Path.Combine(target, StateDatabase.FileName);
            string targetSettings = Path.Combine(target, "settings.json");
            if (File.Exists(targetDb) || File.Exists(targetSettings))
                throw new InvalidOperationException("This folder already contains TIA Assist data. Choose an empty folder.");
            bool copiedDb = false;
            bool copiedSettings = false;
            try
            {
                File.Copy(Path.Combine(Folder, StateDatabase.FileName), targetDb);
                copiedDb = true;
                File.Copy(settingsFile, targetSettings);
                copiedSettings = true;
                using (var verification = new StateDatabase(target)) verification.Load();
                Write(pointer, target);
                Folder = target;
            }
            catch
            {
                if (copiedDb) File.Delete(targetDb);
                if (copiedSettings) File.Delete(targetSettings);
                throw;
            }
        }
    }

    public static Uri Endpoint(Settings settings, string resource = "chat/completions")
    {
        if (!Uri.TryCreate(settings.ApiUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Enter an HTTPS API base URL or a local HTTP endpoint.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/" + resource);
    }

    private static void Validate(Settings settings)
    {
        _ = Endpoint(settings);
        if (settings.ContextTokens is < 4096 or > 1000000)
            throw new InvalidOperationException("Context size must be between 4,096 and 1,000,000 tokens.");
        if (settings.ApiMode is not ("auto" or "responses" or "chat-completions"))
            throw new InvalidOperationException("Select a supported API mode.");
        if (settings.ReasoningEffort is not ("" or "low" or "medium" or "high" or "xhigh" or "max"))
            throw new InvalidOperationException("Select a supported reasoning effort.");
        if (settings.ToolRoundLimit < 0)
            throw new InvalidOperationException("The tool round limit must be zero or a positive integer.");
    }

    private static void Write(string path, string value) => Write(path, Encoding.UTF8.GetBytes(value));

    private static void Write(string path, byte[] value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static string ValidateProject(string path)
    {
        string full = Path.GetFullPath(path);
        if (!Regex.IsMatch(Path.GetExtension(full), @"^\.(ap|als)\d{2}$", RegexOptions.IgnoreCase)
            || !File.Exists(full))
            throw new InvalidOperationException("Select an existing TIA Portal project file.");
        return full;
    }
}

internal sealed class StateDatabase : IDisposable
{
    public const string FileName = "chats.sqlite3";
    private IntPtr db;
    public StateDatabase(string folder)
    {
        int result = Open(Path.Combine(folder, FileName), out db, 6, IntPtr.Zero);
        try
        {
            Check(result);
            Execute("CREATE TABLE IF NOT EXISTS workspace (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
        }
        catch { Dispose(); throw; }
    }

    public Workspace Load()
    {
        Check(Prepare(db, "SELECT payload FROM workspace WHERE id = 1", -1, out var statement, IntPtr.Zero));
        try
        {
            int result = Advance(statement);
            if (result == 101) return new Workspace();
            if (result != 100) throw Error();
            return JsonSerializer.Deserialize<Workspace>(Marshal.PtrToStringUTF8(Column(statement, 0))!, LocalData.Json)
                ?? throw new IOException("The local workspace could not be read.");
        }
        finally { FinalizeStatement(statement); }
    }

    public void Save(Workspace workspace)
    {
        Check(Prepare(db, "INSERT OR REPLACE INTO workspace VALUES (1, ?1)", -1, out var statement, IntPtr.Zero));
        try
        {
            Check(Bind(statement, 1, JsonSerializer.Serialize(workspace, LocalData.Json), -1, new IntPtr(-1)));
            if (Advance(statement) != 101) throw Error();
        }
        finally { FinalizeStatement(statement); }
    }

    private void Execute(string sql) => Check(Exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    private void Check(int result) { if (result != 0) throw Error(); }
    private IOException Error() => new(Marshal.PtrToStringUTF8(ErrorMessage(db)) ?? "Could not read the local database.");
    public void Dispose() { if (db != IntPtr.Zero) { Close(db); db = IntPtr.Zero; } }

    private const string Library = "winsqlite3.dll";
    [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr database, int flags, IntPtr vfs);
    [DllImport(Library, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(IntPtr database);
    [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ErrorMessage(IntPtr database);
    [DllImport(Library, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr data, IntPtr error);
    [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Bind(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, IntPtr destructor);
    [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Advance(IntPtr statement);
    [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Column(IntPtr statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(IntPtr statement);
}
