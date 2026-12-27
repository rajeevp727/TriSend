using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TriSend.Api.Services;

// GitHub stores only authenticated ciphertext on an isolated data-only branch.
// Public ciphertext is an explicit operator opt-in, never actual private read access.
// No caller chooses the repository, branch, file path or account identifier.
public sealed class GitHubAccountStore(IConfiguration config, HttpClient http)
{
    public const int MaximumDocumentBytes = 700_000;
    const string Format = "trisend-account-gcm-v1";
    const string StoreFormat = "bullioniq-encrypted-account-store-v1";
    const string Repo = "rajeevp727/BullionIQ";
    const string Branch = "account-data";
    const string FilePath = "storage/accounts.json";
    const string Prefix = "https://api.github.com/repos/" + Repo;
    const int MaximumResponseBytes = 2_000_000;
    public sealed record Snapshot(string Revision, JsonElement Document, string BlobSha);
    public sealed class Conflict : Exception { }
    public sealed class InvalidDocument : Exception { }

    sealed record Settings(long RepoId, string Credential, byte[] PathKey, string Active, Dictionary<string, byte[]> Keys);
    static byte[] Key(string? value)
    {
        var bytes = Convert.FromBase64String(value ?? "");
        if (bytes.Length != 32) throw new InvalidOperationException("Storage unavailable");
        return bytes;
    }
    Settings ReadSettings()
    {
        if (!config.GetValue<bool>("AccountStore:Enabled") ||
            !long.TryParse(config["AccountStore:RepositoryId"], out var id) || id <= 0)
            throw new InvalidOperationException("Storage unavailable");
        var credential = config["AccountStore:GitHubToken"];
        var active = config["AccountStore:ActiveKey"];
        if (string.IsNullOrWhiteSpace(credential) || string.IsNullOrWhiteSpace(active))
            throw new InvalidOperationException("Storage unavailable");
        var keys = config.GetSection("AccountStore:EncryptionKeys").GetChildren().ToDictionary(k => k.Key, k => Key(k.Value), StringComparer.Ordinal);
        if (keys.Count is < 1 or > 16 || !keys.ContainsKey(active) ||
            keys.Keys.Any(k => !Regex.IsMatch(k, "^[a-zA-Z0-9_-]{1,64}$")))
            throw new InvalidOperationException("Storage unavailable");
        var pathKey = Key(config["AccountStore:PathKey"]);
        if (keys.Values.Any(k => CryptographicOperations.FixedTimeEquals(k, pathKey)))
            throw new InvalidOperationException("Storage unavailable");
        return new(id, credential, pathKey, active, keys);
    }
    static void Clear(Settings s)
    {
        CryptographicOperations.ZeroMemory(s.PathKey);
        foreach (var key in s.Keys.Values) CryptographicOperations.ZeroMemory(key);
    }
    static string Path(Settings s, Guid user) =>
        Convert.ToHexString(HMACSHA256.HashData(s.PathKey, Encoding.UTF8.GetBytes("bullioniq:" + user.ToString("D")))).ToLowerInvariant();
    static byte[] Aad(Settings s, string path, string keyId) => Encoding.UTF8.GetBytes($"{Format}:{s.RepoId}:{Branch}:{FilePath}:{path}:{keyId}");
    static byte[] Derived(Settings s, string path, string keyId) => HKDF.DeriveKey(HashAlgorithmName.SHA256,
        s.Keys[keyId], 32, Encoding.UTF8.GetBytes(Format), Aad(s, path, keyId));
    static string BlobSha(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        return Convert.ToHexString(SHA1.HashData([..header, ..bytes])).ToLowerInvariant(); // Git object identity, not encryption.
    }

    async Task<(int Status, JsonElement Body)> Send(Settings s, HttpMethod method, string suffix, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Prefix + suffix);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.Credential);
        request.Headers.UserAgent.ParseAdd("TriSend-PrivateAccountStore/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode) return (status, default);
        if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw new InvalidOperationException("Storage unavailable");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + n > MaximumResponseBytes) throw new InvalidOperationException("Storage unavailable");
            buffer.Write(chunk, 0, n);
        }
        using var json = JsonDocument.Parse(buffer.ToArray());
        return (status, json.RootElement.Clone());
    }
    static (byte[] Bytes, string Sha) File(JsonElement file, string path)
    {
        if (file.GetProperty("type").GetString() != "file" || file.GetProperty("path").GetString() != path ||
            file.GetProperty("encoding").GetString() != "base64")
            throw new InvalidOperationException("Storage unavailable");
        var bytes = Convert.FromBase64String(file.GetProperty("content").GetString()!);
        var sha = file.GetProperty("sha").GetString();
        if (bytes.Length > 1_000_000 || bytes.Length != file.GetProperty("size").GetInt32() || sha != BlobSha(bytes))
            throw new InvalidOperationException("Storage unavailable");
        return (bytes, sha!);
    }
    static bool DirectoryEntry(JsonElement entries,string path,string type)
    {
        if(entries.ValueKind!=JsonValueKind.Array||entries.GetArrayLength()!=1)return false;
        var entry=entries[0];
        return entry.GetProperty("path").GetString()==path&&entry.GetProperty("type").GetString()==type;
    }
    async Task VerifyRepository(Settings s, CancellationToken ct)
    {
        var (status, repo) = await Send(s, HttpMethod.Get, "", null, ct);
        if (status != 200 || repo.GetProperty("id").GetInt64() != s.RepoId || repo.GetProperty("full_name").GetString() != Repo ||
            repo.GetProperty("default_branch").GetString() != "main" || repo.GetProperty("archived").GetBoolean() ||
            repo.GetProperty("fork").GetBoolean())
            throw new InvalidOperationException("Storage unavailable");
        var visibility=repo.GetProperty("visibility").GetString();
        var isPrivate=repo.GetProperty("private").GetBoolean();
        // A public repo cannot hide ciphertext. Never allow it by default.
        if(!(isPrivate&&visibility=="private")&&
           !(!isPrivate&&visibility=="public"&&config.GetValue<bool>("AccountStore:AllowPublicCiphertext")))
            throw new InvalidOperationException("Storage unavailable");
        var (rootStatus, root) = await Send(s,HttpMethod.Get,"/contents?ref="+Branch,null,ct);
        var (directoryStatus, directory) = await Send(s,HttpMethod.Get,"/contents/storage?ref="+Branch,null,ct);
        if(rootStatus!=200||!DirectoryEntry(root,"storage","dir")||directoryStatus!=200||!DirectoryEntry(directory,FilePath,"file"))
            throw new InvalidOperationException("Storage branch must contain only the account JSON");
    }
    sealed record FileState(Dictionary<string,JsonElement> Accounts,string Sha);
    async Task<FileState> ReadFile(Settings s,CancellationToken ct)
    {
        var (status,result)=await Send(s,HttpMethod.Get,"/contents/"+FilePath+"?ref="+Branch,null,ct);
        if(status!=200)throw new InvalidOperationException("Storage unavailable");
        var (bytes,sha)=File(result,FilePath);
        using var json=JsonDocument.Parse(bytes);
        var root=json.RootElement;
        if(!Exact(root,"format","accounts")||root.GetProperty("format").GetString()!=StoreFormat||
            root.GetProperty("accounts").ValueKind!=JsonValueKind.Object)throw new InvalidOperationException("Storage unavailable");
        var accounts=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var entry in root.GetProperty("accounts").EnumerateObject())
        {
            var e=entry.Value;
            if(!Regex.IsMatch(entry.Name,"^[a-f0-9]{64}$")||!Exact(e,"format","keyId","nonce","tag","ciphertext")||
                e.GetProperty("format").GetString()!=Format||!Regex.IsMatch(e.GetProperty("keyId").GetString()??"","^[a-zA-Z0-9_-]{1,64}$")||e.GetProperty("nonce").GetBytesFromBase64().Length!=12||
                e.GetProperty("tag").GetBytesFromBase64().Length!=16||e.GetProperty("ciphertext").GetBytesFromBase64().Length==0||
                !accounts.TryAdd(entry.Name,e.Clone()))throw new InvalidOperationException("Storage unavailable");
        }
        return new(accounts,sha);
    }
    static Snapshot? ReadCore(Settings s,Guid user,string path,FileState file)
    {
        if(!file.Accounts.TryGetValue(path,out var entry))return null;
        try { return Decrypt(s,user,path,JsonSerializer.SerializeToUtf8Bytes(entry),file.Sha); }
        catch { throw new InvalidOperationException("Storage unavailable"); }
    }
    static byte[] Encrypt(Settings s, string path, string revision, JsonElement document)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new { revision, document });
        var key = Derived(s, path, s.Active);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var cipher = new byte[plain.Length];
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, Aad(s, path, s.Active));
            return JsonSerializer.SerializeToUtf8Bytes(new { format = Format, keyId = s.Active, nonce, tag, ciphertext = cipher });
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }
    static Snapshot Decrypt(Settings s, Guid user, string path, byte[] bytes, string sha)
    {
        using var envelope = JsonDocument.Parse(bytes);
        var e = envelope.RootElement;
        if (!Exact(e, "format", "keyId", "nonce", "tag", "ciphertext") || e.GetProperty("format").GetString() != Format)
            throw new InvalidOperationException("Storage unavailable");
        var keyId = e.GetProperty("keyId").GetString()!;
        var key = Derived(s, path, keyId);
        var cipher = e.GetProperty("ciphertext").GetBytesFromBase64();
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(e.GetProperty("nonce").GetBytesFromBase64(), cipher, e.GetProperty("tag").GetBytesFromBase64(), plain, Aad(s, path, keyId));
            using var json = JsonDocument.Parse(plain);
            var p = json.RootElement;
            if (!Exact(p, "revision", "document") || !Guid.TryParseExact(p.GetProperty("revision").GetString(), "D", out _))
                throw new InvalidOperationException("Storage unavailable");
            var document = p.GetProperty("document");
            ValidateDocument(document, user);
            return new(p.GetProperty("revision").GetString()!, document.Clone(), sha);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
    public async Task<Snapshot?> Read(Guid user, CancellationToken ct)
    {
        var s = ReadSettings();
        try { await VerifyRepository(s, ct); return ReadCore(s,user,Path(s,user),await ReadFile(s,ct)); }
        finally { Clear(s); }
    }
    public async Task<Snapshot> Write(Guid user, string? expected, JsonElement document, CancellationToken ct)
    {
        ValidateDocument(document, user);
        if (expected is not null && !Guid.TryParseExact(expected, "D", out _)) throw new InvalidDocument();
        var s = ReadSettings();
        try
        {
            await VerifyRepository(s, ct);
            var path=Path(s,user);
            var file=await ReadFile(s,ct);
            var current=ReadCore(s,user,path,file);
            if(current?.Revision!=expected)throw new Conflict();
            var revision=Guid.NewGuid().ToString("D");
            var bytes=Encrypt(s,path,revision,document);
            var verified=Decrypt(s,user,path,bytes,file.Sha);
            if(verified.Revision!=revision||!JsonElement.DeepEquals(verified.Document,document))throw new InvalidOperationException("Storage unavailable");
            using(var envelope=JsonDocument.Parse(bytes))file.Accounts[path]=envelope.RootElement.Clone();
            var aggregate=JsonSerializer.SerializeToUtf8Bytes(new { format=StoreFormat,accounts=file.Accounts });
            if(aggregate.Length>1_000_000)throw new InvalidDocument();
            var sha=BlobSha(aggregate);
            var body=new Dictionary<string,string>
            {
                ["message"]="Update encrypted account JSON",["branch"]=Branch,["content"]=Convert.ToBase64String(aggregate),["sha"]=file.Sha
            };
            // Compare the whole-file Git blob SHA, so concurrent changes to
            // any account cannot replace another account's committed envelope.
            var (status,response)=await Send(s,HttpMethod.Put,"/contents/"+FilePath,body,ct);
            if(status==409)throw new Conflict();
            if(status!=200||response.GetProperty("content").GetProperty("sha").GetString()!=sha)
                throw new InvalidOperationException("Storage confirmation unavailable");
            return verified;
        }
        finally { Clear(s); }
    }

    public static bool Exact(JsonElement value, params string[] fields) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(fields.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    static void Require(bool valid) { if (!valid) throw new InvalidDocument(); }
    static bool Text(JsonElement e, int max, bool nonempty = false) =>
        e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= max && (!nonempty || !string.IsNullOrWhiteSpace(e.GetString()));
    static bool Num(JsonElement e, double min, double max) => e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var n) && double.IsFinite(n) && n >= min && n <= max;
    static bool Bool(JsonElement e) => e.ValueKind is JsonValueKind.True or JsonValueKind.False;
    static bool Day(JsonElement e) => e.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    static void Ledger(JsonElement l)
    {
        Require(Exact(l,"profile","targets","purchases","revision","updatedAt"));
        Require(Text(l.GetProperty("revision"),100,true) && Text(l.GetProperty("updatedAt"),64,true) && DateTimeOffset.TryParse(l.GetProperty("updatedAt").GetString(), out _));
        var p=l.GetProperty("profile"); var t=l.GetProperty("targets"); var rows=l.GetProperty("purchases");
        Require(Exact(p,"name","dob") && Text(p.GetProperty("name"),100) && (p.GetProperty("dob").GetString()=="" || Day(p.GetProperty("dob"))));
        Require(Exact(t,"gold","silver") && Num(t.GetProperty("gold"),0,100000) && Num(t.GetProperty("silver"),0,100000));
        Require(rows.ValueKind==JsonValueKind.Array && rows.GetArrayLength()<=5000);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var optionalText=new[]{"purity","jeweller","notes"};
        var optionalNumber=new[]{"ratePerGram","gstPercent","makingCharges","metalValue","gstAmount","landedRatePerGram"};
        var required=new[]{"id","date","metal","weightGrams","totalPaid"};
        foreach(var row in rows.EnumerateArray())
        {
            Require(row.ValueKind==JsonValueKind.Object);
            var names=row.EnumerateObject().Select(x=>x.Name).ToArray();
            Require(names.Distinct().Count()==names.Length && required.All(n=>names.Contains(n)) && names.All(n=>required.Contains(n)||optionalText.Contains(n)||optionalNumber.Contains(n)));
            Require(Text(row.GetProperty("id"),100,true) && seen.Add(row.GetProperty("id").GetString()!) && Day(row.GetProperty("date")) &&
                (row.GetProperty("metal").GetString() is "gold" or "silver") && Num(row.GetProperty("weightGrams"),.001,100000) && Num(row.GetProperty("totalPaid"),0,1_000_000_000));
            var weight=row.GetProperty("weightGrams").GetDouble()*1000;
            Require(Math.Abs(weight-Math.Round(weight))<=.000001);
            foreach(var n in optionalText) if(row.TryGetProperty(n,out var v)) Require(Text(v, 5000));
            foreach(var n in optionalNumber) if(row.TryGetProperty(n,out var v)) Require(Num(v,0,double.MaxValue));
        }
    }
    public static void ValidateDocument(JsonElement d, Guid user)
    {
        try
        {
            Require(Encoding.UTF8.GetByteCount(d.GetRawText())<=MaximumDocumentBytes &&
                Exact(d,"format","accountId","revision","ledger","backup","alerts") &&
                d.GetProperty("format").GetString()=="bullioniq-account-json-v1" &&
                d.GetProperty("accountId").GetString()==user.ToString("D") && Text(d.GetProperty("revision"),100,true));
            Ledger(d.GetProperty("ledger"));
            if(d.GetProperty("backup").ValueKind!=JsonValueKind.Null) Ledger(d.GetProperty("backup"));
            var alerts=d.GetProperty("alerts");
            Require(Exact(alerts,"revision","preferences","history") && Text(alerts.GetProperty("revision"),100,true));
            var pref=alerts.GetProperty("preferences");
            Require(Exact(pref,"monthlyReminder","emailDelivery","gold","silver") && Bool(pref.GetProperty("monthlyReminder")) && pref.GetProperty("emailDelivery").ValueKind==JsonValueKind.False);
            foreach(var m in new[]{"gold","silver"})
            {
                var r=pref.GetProperty(m);
                Require(Exact(r,"enabled","dipPct") && Bool(r.GetProperty("enabled")) && Num(r.GetProperty("dipPct"),double.Epsilon,100));
            }
            var history=alerts.GetProperty("history");
            Require(history.ValueKind==JsonValueKind.Array && history.GetArrayLength()<=10000);
            var ids=new HashSet<string>(StringComparer.Ordinal);
            foreach(var e in history.EnumerateArray())
            {
                Require(Text(e.GetProperty("id"),100,true) && ids.Add(e.GetProperty("id").GetString()!) && Day(e.GetProperty("createdDate")) && e.GetProperty("deliveryStatus").GetString()=="local-notification");
                var id=e.GetProperty("id").GetString();
                if(e.GetProperty("type").GetString()=="monthly-reminder")
                    Require(Exact(e,"id","type","createdDate","deliveryStatus") && id=="monthly:"+e.GetProperty("createdDate").GetString()![..7]);
                else Require(Exact(e,"id","type","metal","observationDate","priceInrPerGram","dipPct","createdDate","deliveryStatus") &&
                    e.GetProperty("type").GetString()=="price-dip" && (e.GetProperty("metal").GetString() is "gold" or "silver") &&
                    Day(e.GetProperty("observationDate")) && id=="dip:"+e.GetProperty("metal").GetString()+":"+e.GetProperty("observationDate").GetString() &&
                    Num(e.GetProperty("priceInrPerGram"),double.Epsilon,double.MaxValue) && Num(e.GetProperty("dipPct"),double.Epsilon,100));
            }
        }
        catch (Exception e) when (e is not InvalidDocument) { throw new InvalidDocument(); }
    }
}
