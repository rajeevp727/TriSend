using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using TriSend.Api.Controllers;
using TriSend.Api.Services;

public static class GitHubStoreTests
{
    static void Check(bool condition)
    {
        if (!condition) throw new Exception("Private account store assertion failed");
    }
    static async Task Reject<T>(Func<Task> operation) where T:Exception
    {
        try { await operation(); } catch (T) { return; }
        throw new Exception("Expected failure");
    }
    static JsonElement Doc(Guid id, string name="Owner") => JsonSerializer.SerializeToElement(new
    {
        format="bullioniq-account-json-v1", accountId=id.ToString("D"), revision=Guid.NewGuid().ToString("D"),
        ledger=new { profile=new { name,dob="" }, targets=new { gold=2,silver=200 },purchases=Array.Empty<object>(), revision=Guid.NewGuid().ToString("D"), updatedAt=DateTimeOffset.UtcNow.ToString("O") },
        backup=(object?)null,alerts=new { revision=Guid.NewGuid().ToString("D"),preferences=new { monthlyReminder=false,emailDelivery=false,gold=new {enabled=false,dipPct=5},silver=new {enabled=false,dipPct=5}},history=Array.Empty<object>() }
    });
    static string Key()=>Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public static async Task Run()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["AccountStore:Enabled"]="true",["AccountStore:RepositoryId"]="42",["AccountStore:GitHubToken"]="synthetic",
            ["AccountStore:PathKey"]=Key(),["AccountStore:ActiveKey"]="v1",["AccountStore:EncryptionKeys:v1"]=Key(),
            ["Auth:Jwt:SigningKey"]=Key(),["Auth:Jwt:Issuer"]="synthetic",["Auth:Jwt:Audience"]="test"
        }).Build();
        var api=new FakeGitHub();
        using var http=new HttpClient(api);
        var store=new GitHubAccountStore(config,http);
        var a=Guid.NewGuid();var b=Guid.NewGuid();var session=Guid.NewGuid();
        Check(await store.Read(a,default)==null);
        var first=await store.Write(a,null,Doc(a),default);
        Check(api.Files.Count==1 && api.Files.Values.All(x=>!Encoding.UTF8.GetString(x).Contains(a.ToString())&&!Encoding.UTF8.GetString(x).Contains("Owner")));
        Check(await store.Read(b,default)==null && JsonElement.DeepEquals((await store.Read(a,default))!.Document,first.Document));
        await Reject<GitHubAccountStore.InvalidDocument>(async()=>{await store.Write(a,first.Revision,Doc(b),default);});
        await Reject<GitHubAccountStore.Conflict>(async()=>{await store.Write(a,null,Doc(a),default);});
        var second=await store.Write(a,first.Revision,Doc(a,"Updated"),default);
        await Reject<GitHubAccountStore.Conflict>(async()=>{await store.Write(a,first.Revision,Doc(a),default);});
        Check(second.Revision!=first.Revision && JsonElement.DeepEquals((await store.Read(a,default))!.Document,second.Document));
        config["AccountStore:EncryptionKeys:v2"]=Key();config["AccountStore:ActiveKey"]="v2";
        var rotated=await store.Write(a,second.Revision,second.Document,default);
        Check(Encoding.UTF8.GetString(api.Files.Values.Single()).Contains("\"keyId\":\"v2\""));
        var path=api.Files.Keys.Single();var intact=api.Files[path];
        api.Files[path]=Encoding.UTF8.GetBytes("{\"format\":\"tampered\"}");
        await Reject<InvalidOperationException>(async()=>{await store.Write(a,rotated.Revision,Doc(a),default);});
        Check(Encoding.UTF8.GetString(api.Files[path]).Contains("tampered"));
        api.Files[path]=intact;
        config["AccountStore:EncryptionKeys:v2"]=Key();
        await Reject<InvalidOperationException>(async()=>{await store.Read(a,default);});
        api.Files.Remove(path);
        await Reject<InvalidOperationException>(async()=>{await store.Write(a,null,Doc(a),default);});
        Check(api.Files.Count==0);
        api.Public=true;
        await Reject<InvalidOperationException>(async()=>{await store.Write(b,null,Doc(b),default);});
        Check(api.Files.Count==0);
        api.Public=false;
        api.FailWrite=true;
        await Reject<InvalidOperationException>(async()=>{await store.Write(b,null,Doc(b),default);});
        Check(api.Files.Count==1 && await store.Read(b,default)!=null); // committed, lost confirmation; no replay
        string Token(string app,string role,DateTime expiry)
        {
            var claims=new[]{new Claim("sub",a.ToString()),new Claim("sid",session.ToString()),new Claim("app",app),new Claim("role",role)};
            var sign=new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Auth:Jwt:SigningKey"]!)),SecurityAlgorithms.HmacSha256);
            return "Bearer "+new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("synthetic","test",claims,DateTime.UtcNow.AddMinutes(-20),expiry,sign));
        }
        Check(AccountDataController.ValidateIdentity(Token("bullioniq","BullionIQ",DateTime.UtcNow.AddMinutes(5)),config)==(a,session));
        Check(AccountDataController.ValidateIdentity(Token("other","BullionIQ",DateTime.UtcNow.AddMinutes(5)),config)==null);
        Check(AccountDataController.ValidateIdentity(Token("bullioniq","Other",DateTime.UtcNow.AddMinutes(5)),config)==null);
        Check(AccountDataController.ValidateIdentity(Token("bullioniq","BullionIQ",DateTime.UtcNow.AddMinutes(-5)),config)==null);
        Console.WriteLine("Private GitHub storage: synthetic encryption, identity, CAS, recovery, quota and failure checks passed.");
    }
    sealed class FakeGitHub:HttpMessageHandler
    {
        public Dictionary<string,byte[]> Files {get;}=new();
        readonly HashSet<string> history=new();
        public bool Public,FailWrite;
        static string Sha(byte[] bytes)=>Convert.ToHexString(SHA1.HashData([..Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"),..bytes])).ToLowerInvariant();
        static HttpResponseMessage Json(object value,HttpStatusCode status=HttpStatusCode.OK)=>new(status){Content=JsonContent.Create(value)};
        static object Entry(string path,byte[] bytes)=>new{type="file",path,encoding="base64",content=Convert.ToBase64String(bytes),sha=Sha(bytes),size=bytes.Length};
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Check(request.RequestUri!.Host=="api.github.com"&&request.Headers.Authorization?.Parameter=="synthetic");
            var root="/repos/rajeevp727/BullionIQ-Private-Data";
            var url=request.RequestUri.AbsolutePath;
            Check(url.StartsWith(root,StringComparison.Ordinal));
            if(url==root)return Json(new {id=42,full_name="rajeevp727/BullionIQ-Private-Data",@private=!Public,visibility=Public?"public":"private",default_branch="main",archived=false,fork=false});
            if(url==root+"/contents/storage.json")return Json(Entry("storage.json",Encoding.UTF8.GetBytes("{\"format\":\"trisend-private-account-store-v1\"}")));
            if(url==root+"/commits")
            {
                var path=Uri.UnescapeDataString(request.RequestUri.Query.Split("path=")[1]);return Json(history.Contains(path)?new[]{new{sha="prior"}}:Array.Empty<object>());
            }
            var file=url[(root+"/contents/").Length..];
            if(request.Method==HttpMethod.Get)return Files.TryGetValue(file,out var bytes)?Json(Entry(file,bytes)):new(HttpStatusCode.NotFound);
            Check(request.Method==HttpMethod.Put && file.StartsWith("accounts/") && file.EndsWith(".json"));
            using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var p=body.RootElement;
            var existed=Files.TryGetValue(file,out var old);
            if(existed?(!p.TryGetProperty("sha",out var sh)||sh.GetString()!=Sha(old!)):p.TryGetProperty("sha",out _))return new(HttpStatusCode.Conflict);
            var updated=p.GetProperty("content").GetBytesFromBase64();
            Files[file]=updated;history.Add(file);
            if(FailWrite)return new(HttpStatusCode.ServiceUnavailable);
            return Json(new{content=new{sha=Sha(updated)}},existed?HttpStatusCode.OK:HttpStatusCode.Created);
        }
    }
}
