using System.Text.Json;
using Client.Ai;
using Microsoft.AspNetCore.DataProtection;

namespace Server.Services;

/// <summary>
/// Per-user AI provider API keys, encrypted at rest in Server/ai-keys.json — the same
/// file-backed pattern as UserStore, so there is still no database to run.
///
/// Encryption is ASP.NET Core Data Protection, whose key ring is persisted to
/// &lt;content root&gt;/dpkeys (see Program.cs). Be clear about what that buys: it protects a
/// copy of ai-keys.json that leaves the machine — a backup, a stray scp, a snapshot — and
/// it keeps plaintext keys out of a file an admin may well open while looking at
/// users.json. It does NOT defend against someone who already has the server, because the
/// server must be able to decrypt a key to spend it on the user's behalf, so the key ring
/// sits next to the data by necessity. Anything stronger (a passphrase only the user
/// knows) would mean the key is unusable unless they are at the keyboard, which defeats
/// the point of storing it.
///
/// Losing dpkeys makes every stored key undecryptable. That is recoverable — each user
/// pastes their key again — and a stale record is detected on read and reported as absent
/// rather than throwing, so a lost key ring degrades to "no keys saved" instead of a
/// server that 500s on every AI request.
/// </summary>
public class AiKeyStore
{
    private readonly string _filePath;
    private readonly IDataProtector _protector;
    private readonly ILogger<AiKeyStore> _log;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AiKeyStore(IWebHostEnvironment env, IDataProtectionProvider dp, ILogger<AiKeyStore> log)
    {
        _filePath = Path.Combine(env.ContentRootPath, "ai-keys.json");
        // The purpose string scopes the keys: a payload protected for another purpose in
        // this app cannot be unprotected here, even with the same key ring.
        _protector = dp.CreateProtector("Loopback.AiKeys.v1");
        _log = log;
    }

    private sealed class Record
    {
        public string Username { get; set; } = "";
        public string Provider { get; set; } = "";
        public string EncryptedKey { get; set; } = "";
        public string Last4 { get; set; } = "";
        public string Model { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
    }

    /// <summary>Status for every provider, whether or not a key is saved for it.</summary>
    public async Task<List<AiKeyStatus>> GetStatusAsync(string username)
    {
        var records = await ReadForUserAsync(username);
        return AiProviders.All.Select(p =>
        {
            var r = records.FirstOrDefault(x => x.Provider == p);
            return new AiKeyStatus
            {
                Provider = p,
                HasKey = r != null && Decrypt(r) != null,
                Last4 = r?.Last4 ?? "",
                Model = string.IsNullOrWhiteSpace(r?.Model) ? AiProviders.DefaultModel(p) : r!.Model,
                UpdatedAt = r?.UpdatedAt,
            };
        }).ToList();
    }

    /// <summary>The usable key and model for one provider, or null when none is saved.</summary>
    public async Task<(string Key, string Model)?> GetKeyAsync(string username, string provider)
    {
        var r = (await ReadForUserAsync(username)).FirstOrDefault(x => x.Provider == provider);
        if (r == null) return null;
        var key = Decrypt(r);
        if (key == null) return null;
        return (key, string.IsNullOrWhiteSpace(r.Model) ? AiProviders.DefaultModel(provider) : r.Model);
    }

    public async Task SaveAsync(string username, string provider, string apiKey, string model)
    {
        apiKey = apiKey.Trim();
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync();
            all.RemoveAll(x => Same(x.Username, username) && x.Provider == provider);
            all.Add(new Record
            {
                Username = username,
                Provider = provider,
                EncryptedKey = _protector.Protect(apiKey),
                // Enough to recognise which key is saved without being enough to use it.
                Last4 = apiKey.Length >= 4 ? apiKey[^4..] : "",
                Model = (model ?? "").Trim(),
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await WriteAsync(all);
        }
        finally { _lock.Release(); }
    }

    /// <summary>Updates the model without touching the stored key.</summary>
    public async Task<bool> SetModelAsync(string username, string provider, string model)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync();
            var r = all.FirstOrDefault(x => Same(x.Username, username) && x.Provider == provider);
            if (r == null) return false;
            r.Model = (model ?? "").Trim();
            r.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(all);
            return true;
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteAsync(string username, string provider)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync();
            if (all.RemoveAll(x => Same(x.Username, username) && x.Provider == provider) > 0)
                await WriteAsync(all);
        }
        finally { _lock.Release(); }
    }

    /// <summary>Called when an account is removed, so its keys don't outlive it.</summary>
    public async Task DeleteAllForUserAsync(string username)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync();
            if (all.RemoveAll(x => Same(x.Username, username)) > 0)
                await WriteAsync(all);
        }
        finally { _lock.Release(); }
    }

    private string? Decrypt(Record r)
    {
        try { return _protector.Unprotect(r.EncryptedKey); }
        catch (Exception ex)
        {
            // Key ring rotated away or the file was copied from another machine. Report the
            // key as absent rather than throwing — the user can simply paste it again.
            _log.LogWarning(ex, "Could not decrypt the {Provider} key for {User}; treating it as unset.",
                r.Provider, r.Username);
            return null;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private async Task<List<Record>> ReadForUserAsync(string username)
    {
        await _lock.WaitAsync();
        try { return (await ReadAsync()).Where(x => Same(x.Username, username)).ToList(); }
        finally { _lock.Release(); }
    }

    private async Task<List<Record>> ReadAsync()
    {
        if (!File.Exists(_filePath)) return new();
        try
        {
            var json = await File.ReadAllTextAsync(_filePath);
            return JsonSerializer.Deserialize<List<Record>>(json) ?? new();
        }
        catch (Exception ex)
        {
            // A truncated or hand-edited file must not take the whole app down. Saving
            // again rewrites it cleanly.
            _log.LogError(ex, "ai-keys.json could not be read; treating it as empty.");
            return new();
        }
    }

    private async Task WriteAsync(List<Record> all)
    {
        // Write-then-move so an interrupted write can't leave a half-file where every
        // user's keys used to be.
        var tmp = _filePath + ".tmp";
        await File.WriteAllTextAsync(tmp,
            JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _filePath, overwrite: true);
    }
}
