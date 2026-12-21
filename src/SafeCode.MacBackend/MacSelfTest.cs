using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SafeCode.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
namespace SafeCode.Desktop;
internal static class MacSelfTest
{
    private static void CheckDesktopPicker()
    {
        var catalog=JsonNode.Parse("""
            [
                {"id":"default","desktop_model_id":"safecode-cloudcli-default"},
                {"id":"best","desktop_model_id":"safecode-cloudcli-best"},
                {"id":"fable"},{"id":"sonnet"},{"id":"sonnet[1m]"},{"id":"opus"},
                {"id":"opus[1m]"},{"id":"haiku"},{"id":"opusplan"},
                {"id":"vendor/custom","display_name":"Opus 5.5"},
                {"id":"claude-sonnet-latest"},{"id":"claude-haiku-5-5","auto_mode_classifier":true}
            ]
            """)!.AsArray();
        string[] original=["safecode-cloudcli-default","safecode-cloudcli-best","fable","sonnet","sonnet[1m]","opus","opus[1m]","haiku","opusplan",
            "vendor/custom","claude-sonnet-latest"];
        void Check(IEnumerable<string> expected)
        {
            var (models,classifier,_,_)=DesktopKeyAccess.ReadModelCatalog(catalog);
            if(classifier!="claude-haiku-5-5"||!models.Select(m=>(string?)m!["name"]).SequenceEqual(expected)
                ||DesktopKeyAccess.DesktopMenu.Prepare(models,true).Discovery!=null)
                throw new Exception("模型目录隐藏了仍需使用的别名、误用了分类器或改变了排列顺序。");
        }
        Check(original);
        catalog.Insert(2,new JsonObject { ["id"]="claude-opus-5-5" });
        Check(new[]{"claude-opus-5-5"}.Concat(original.Skip(2).Where(id=>!id.StartsWith("opus",StringComparison.Ordinal))));
        if(DesktopKeyAccess.ReadModelCatalog(catalog).HistoryFallback!="safecode-cloudcli-default")
            throw new Exception("精简菜单改变了旧会话的默认路由。");
        foreach(var id in new[]{"claude-opus-5","claude-sonnet-5-5","claude-fable-5-2","claude-haiku-4-5-20251001"})
            catalog.Add(new JsonObject { ["id"]=id });
        Check(["claude-opus-5-5","vendor/custom","claude-sonnet-latest","claude-opus-5",
            "claude-sonnet-5-5","claude-fable-5-2","claude-haiku-4-5-20251001"]);
        foreach(var family in new[]{"opus","sonnet"})
        {
            var pin="claude-"+family+"-5-6";
            var route="safecode-cloudcli-"+family;
            var alias=new JsonObject { ["id"]=family,["desktop_model_id"]=route,["behaves_as"]=pin };
            var legacy=new JsonArray(alias,new JsonObject { ["id"]="claude-"+family+"-5-5" });
            var rows=DesktopKeyAccess.ReadModelCatalog(legacy).Models;
            if(rows.Count!=2||(string?)rows[0]!["name"]!=route||
               (string?)rows[0]!["labelOverride"]!=(family=="opus"?"Opus 5.6 (自动)":"Sonnet 5.6 (自动)"))
                throw new Exception("5.6 alias did not preserve the authorized route.");
            alias["behaves_as"]="claude-"+family+"-5-5";
            if(DesktopKeyAccess.ReadModelCatalog(legacy).Models.Count!=1)
                throw new Exception("Duplicate legacy alias.");
            alias["behaves_as"]=pin;
            legacy.Add(new JsonObject { ["id"]=pin,["supported_effort_levels"]=new JsonArray("medium","max") });
            rows=DesktopKeyAccess.ReadModelCatalog(legacy).Models;
            if(rows.Count!=2||(string?)rows[1]!["name"]!=pin||(string?)rows[1]!["maxEffort"]!="max")
                throw new Exception("5.6 pin should replace its alias.");
        }
        Console.WriteLine("DESKTOP_PICKER_FILTERS_ONLY_VERSIONED_FAMILIES_OK");
    }

    private static async Task CheckSplitSessionDirectories()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var profile = Path.Combine(root,"package-cache");
            var native = Path.Combine(root,"native-data");
            Directory.CreateDirectory(Path.Combine(profile,"configLibrary"));
            Directory.CreateDirectory(native);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            void SetAccount(string directory, Guid id) => File.WriteAllText(Path.Combine(directory,"config.json"),
                JsonSerializer.Serialize(new { lastKnownAccountUuid = id }));
            SetAccount(native,first);
            string? Locate() => DesktopWebHistory.FindAccountRoot(profile,native,profile);
            if (Locate() != Path.Combine(native,"claude-code-sessions",first.ToString("D")))
                throw new Exception("找不到与托管配置分开存储的 Desktop 会话。");
            SetAccount(profile,second);
            if (Locate() != Path.Combine(profile,"claude-code-sessions",second.ToString("D")))
                throw new Exception("未保留当前目录中的已登录账户。");

            var organization = Guid.NewGuid().ToString("D");
            var session = Guid.NewGuid();
            string Record(string directory, Guid account, string org) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(directory,"claude-code-sessions",account.ToString("D"),org)).FullName,"local_"+session+".json");
            void SetMode(string file, string mode) => File.WriteAllText(file,
                JsonSerializer.Serialize(new {cliSessionId=session,permissionMode=mode,cwd=native}));
            SetMode(Record(native,first,organization),"plan");
            SetMode(Record(native,second,Guid.NewGuid().ToString("D")),"auto");
            var modes = new DesktopWebHistory.SessionModes(profile,organization,native);
            if (modes.Read(session) is not null)
                throw new Exception("权限模式读取跨越了当前账户或组织。");
            SetAccount(profile,first);
            if (modes.Read(session) != "plan" || modes.PlanWorkspace(session) != native)
                throw new Exception("未从同账户的原生会话目录读取计划模式。");
            foreach (object? flag in new object?[] { true, false, "true", null })
            {
                const string model = "safecode-claude-desktop/example";
                File.WriteAllText(Record(native,first,organization),JsonSerializer.Serialize(new
                {
                    cliSessionId=session,permissionMode="auto",model,ultracode=true,sessionSettings=new { ultracode=flag }
                }));
                var selected = await modes.ReadForSendAsync(session,CancellationToken.None);
                if (selected?.Mode != "auto" || selected?.UltracodeModel != (flag is true ? model : null))
                    throw new Exception("未按当前会话的原生开关读取 GPT 强度。");
            }
            SetMode(Record(native,first,organization),"plan");
            var coworkSession = Guid.NewGuid();
            var cowork = Path.Combine(native,"local-agent-mode-sessions",first.ToString("D")[..8]);
            var coworkRoot = Directory.CreateDirectory(Path.Combine(cowork,organization[..8])).FullName;
            var coworkId = "local_"+Guid.NewGuid().ToString("D");
            File.WriteAllText(Path.Combine(coworkRoot,coworkId+".json"),
                JsonSerializer.Serialize(new {sessionId=coworkId,cliSessionId=coworkSession}));
            var origin = Path.Combine(cowork,organization[..8]+".profile-origin.json");
            File.WriteAllText(origin,JsonSerializer.Serialize(new {mode="local",org=Guid.NewGuid()}));
            if (modes.Read(coworkSession) != null)
                throw new Exception("Chat 权限模式跨越了当前组织。");
            File.WriteAllText(origin,JsonSerializer.Serialize(new {mode="local",org=organization}));
            if (modes.Read(coworkSession) != "cowork" || modes.Read(Guid.NewGuid()) != null)
                throw new Exception("未区分已确认的 Chat 会话和缺失权限模式的 Code 会话。");
            var preferred = Record(profile,first,organization);
            File.WriteAllText(preferred,JsonSerializer.Serialize(new {cliSessionId=session}));
            if (modes.Read(session) != "plan")
                throw new Exception("未从同账户的原生记录补读已保存的计划模式。");
            var uiId = "local_"+session.ToString("D");
            File.WriteAllText(preferred,JsonSerializer.Serialize(new {
                sessionId=uiId,cliSessionId=Guid.NewGuid(),permissionMode="plan",cwd=profile
            }));
            if (modes.Read(session) != "plan" || modes.PlanWorkspace(session) != profile)
                throw new Exception("桌面 UI 会话和 CLI 的标识不同时，丢失了用户选择的计划模式。");
            File.WriteAllText(preferred,JsonSerializer.Serialize(new {sessionId=uiId,permissionMode="auto"}));
            if (modes.Read(session) != "auto")
                throw new Exception("新会话保存的 Auto 模式被旧 CLI 记录覆盖。");
            SetMode(preferred,"manual");
            if (modes.Read(session) != "default")
                throw new Exception("缓存的备用会话记录覆盖了首选目录中的手动模式。");
            SetMode(preferred,"acceptEdits");
            if (modes.Read(session) != "acceptEdits")
                throw new Exception("读取到了旧的会话权限模式。");
            File.Delete(preferred);
            File.Delete(Path.Combine(native,"config.json"));
            if (modes.Read(session) != "plan" || modes.PlanWorkspace(session) != native)
                throw new Exception("会话目录没有重复保存账户配置时，已选择的计划模式丢失。");
            if (modes.Read(Guid.NewGuid()) != null ||
                new DesktopWebHistory.SessionModes(profile,Guid.NewGuid().ToString(),native).Read(session) != null)
                throw new Exception("备用目录必须同时匹配当前组织和本轮会话。");
            var extra = Path.Combine(root,"second-session-store");
            SetMode(Record(extra,first,organization),"auto");
            if (new DesktopWebHistory.SessionModes(profile,organization,native,extra).Read(session) != null)
                throw new Exception("两个未标明当前账户的备用目录有冲突时选择了权限模式。");
            SetAccount(native,second);
            if (modes.Read(session) != null)
                throw new Exception("从已切换账户的备用目录读取了权限模式。");
            File.Delete(Path.Combine(native,"config.json"));
            File.Delete(Path.Combine(profile,"config.json"));
            if (modes.Read(session) != null)
                throw new Exception("未确认当前账户时读取了权限模式。");
            Console.WriteLine("DESKTOP_SESSION_MODE_SPLIT_DIRECTORIES_AND_ACCOUNT_SCOPE_OK");
        }
        finally { Directory.Delete(root,true); }
    }

    private static void CheckNativePlanPreview()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var config = Path.Combine(root,".claude");
            var cwd = Path.Combine(root,"sample");
            var state = Path.Combine(root,"SafeCode");
            var uuid = Guid.NewGuid();
            const string slug = "sample-review";
            var folder = Path.Combine(config,"projects",System.Text.RegularExpressions.Regex.Replace(cwd,@"[^A-Za-z0-9]","-"));
            Directory.CreateDirectory(folder);
            var transcript = Path.Combine(folder,uuid+".jsonl");
            var target = Path.Combine(config,"plans",slug+".md");
            void Record(string path,bool subAgent=false) => File.WriteAllText(transcript,JsonSerializer.Serialize(new {
                type="attachment",sessionId=uuid,cwd,slug,attachment=new {type="plan_mode",planFilePath=path,isSubAgent=subAgent}
            })+"\n");
            bool Save(string text) => DesktopPlanReview.SaveNativePlan(config,cwd,uuid,state,Encoding.UTF8.GetBytes(text));
            Record(Path.Combine(root,"elsewhere.md"));
            if (Save("unrelated")) throw new Exception("接受了不属于本地计划目录的路径。");
            Record(target,true);
            if (Save("subagent")) throw new Exception("子任务计划覆盖了主会话。");
            Record(target);
            const string initial = "先读取样例。";
            if (!Save(initial) || File.ReadAllText(target)!=initial) throw new Exception("未写入本机计划预览。");
            using (var previous = new StreamReader(new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete)))
            {
                if (!Save("修订后的说明") || !Save("修订后的说明") || File.ReadAllText(target)!="修订后的说明" ||
                    previous.ReadToEnd()!=initial)
                    throw new Exception("计划修订或重放失败。");
            }
            File.WriteAllText(target,"本机修改");
            if (Save("远端修订") || File.ReadAllText(target)!="本机修改") throw new Exception("覆盖了本机修改。");
            File.Delete(target);
            var other = Path.Combine(root,"other.md");
            File.WriteAllText(other,"保留");
            File.CreateSymbolicLink(target,other);
            if (Save("换目标") || File.ReadAllText(other)!="保留") throw new Exception("计划预览跟随了符号链接。");
        }
        finally { Directory.Delete(root,true); }
    }


    private static void CheckSavedLoginProfiles()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(directory, "profiles.aes");
            var store = new SavedLoginStore(path, LocalSecrets.Protect, LocalSecrets.Unprotect);
            var first = new ConnectionSettings("first.example", "dev", "fixture-one", 22);
            var second = new ConnectionSettings("second.example", "dev", "fixture-two", 2222);
            var altUser = first with { Username = "Dev", Password = "fixture-three" };
            var altPort = first with { Port = 2222 };
            File.WriteAllBytes(path, LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(first, JsonDefaults.Options)));
            if (store.Load() != first || store.List().Length != 1) throw new Exception("旧登录记录未迁入。");
            foreach (var settings in new[] { second, altUser, altPort, first }) store.Save(settings);
            if (store.List().Length != 4 || store.Load() != first || store.Find("SECOND.EXAMPLE", "dev", 2222) != second ||
                store.Find(first.Host, "Dev", 22) != altUser || store.Find(first.Host, "dev", 2222) != altPort)
                throw new Exception("服务器切换或去重错误。");
            var replaced = first with { Host = "new.example", Password = "fixture-new" };
            store.Save(replaced, first);
            string metadata = JsonSerializer.Serialize(store.List(), JsonDefaults.Options);
            if (metadata.Contains("password", StringComparison.OrdinalIgnoreCase) || metadata.Contains("fixture") ||
                store.List().Length != 4 || store.Load() != replaced)
                throw new Exception("服务器列表或入口迁移错误。");
            var legacy = JsonSerializer.Deserialize<ConnectionSettings>(LocalSecrets.Unprotect(File.ReadAllBytes(path)), JsonDefaults.Options);
            if (legacy != replaced) throw new Exception("旧客户端无法读取当前登录记录。");
            File.WriteAllBytes(path, [1, 2, 3]);
            if (store.Load() != first || store.List().Length != 4) throw new Exception("多服务器登录备份恢复失败。");
        }
        finally { Directory.Delete(directory, true); }
    }

    public static async Task RunAsync()
    {
        LocalSecrets.Initialize(RandomNumberGenerator.GetBytes(32));byte[] plain=Encoding.UTF8.GetBytes("fixture-password-not-a-real-secret");byte[] cipher=LocalSecrets.Protect(plain);
        if(!LocalSecrets.Unprotect(cipher).SequenceEqual(plain))throw new Exception("加密保存往返失败。");
        cipher[^1]^=1;try{LocalSecrets.Unprotect(cipher);throw new Exception("接受了被改写的密文。");}catch(CryptographicException){}
        CheckSavedLoginProfiles();
        await CheckSplitSessionDirectories();
        CheckNativePlanPreview();
        ClaudeDesktopLanguageChecks.Run();
        if(MacClients.Quote("a'b")!="'a'\\''b'")throw new Exception("Shell 参数转义失败。");
        string Feed(string suffix)=>JsonSerializer.Serialize(new{tag_name="Beta-0.4.4.2",draft=false,prerelease=true,assets=new[]{new{name="SafeCode-Beta-0.4.4.2-"+suffix,browser_download_url="https://github.com/Muchuaner/safe-code/releases/download/Beta-0.4.4.2/SafeCode-Beta-0.4.4.2-"+suffix,digest="sha256:"+new string('a',64),size=123}}});
        using(var win=JsonDocument.Parse(Feed("Setup-x64.exe")))if(ClientServices.ParseRelease(win.RootElement,"Beta-0.4.4.1","macOS-arm64.dmg").CanInstall)throw new Exception("Mac 更新误选 Windows 安装包。");
        using(var mac=JsonDocument.Parse(Feed("macOS-arm64.dmg")))if(!ClientServices.ParseRelease(mac.RootElement,"Beta-0.4.4.1","macOS-arm64.dmg").CanInstall||ClientServices.ParseRelease(mac.RootElement,"Beta-0.4.4.1","macOS-x64.dmg").CanInstall)throw new Exception("架构筛选失败。");
        CheckDesktopPicker();
        var catalog=JsonNode.Parse("""
            [
                {"id":"default","display_name":"Default (recommended)","desktop_model_id":"safecode-cloudcli-default"},
                {"id":"opus","display_name":"Opus","anthropic_family_tier":"opus","behaves_as":"claude-fixture-opus",
                 "supported_effort_levels":["max","low","ultracode"],"supports_1m":true,
                 "desktop_model_id":"safecode-cloudcli-opus","desktop_ultracode_model_id":"safecode-ultracode/opus","ultracode_supports_1m":true},
                {"id":"vendor/custom-model","supported_effort_levels":["high","low"]},
                {"id":"opusplan","desktop_model_id":"safecode-cloudcli-opusplan"},
                {"id":"claude-fixture-classifier","auto_mode_classifier":true}
            ]
            """)!.AsArray();
        var (models,classifier,_,_)=DesktopKeyAccess.ReadModelCatalog(catalog);
        string[] names=["safecode-cloudcli-default","safecode-cloudcli-opus","safecode-ultracode/opus",
            "vendor/custom-model","safecode-cloudcli-opusplan"];
        if(!models.Select(model=>(string?)model?["name"]).SequenceEqual(names)||
           (string?)models[1]!["maxEffort"]!="max"||(bool?)models[1]!["supports1m"]!=true||
           (string?)models[2]!["maxEffort"]!="xhigh"||(bool?)models[2]!["supports1m"]!=true||
           (string?)models[1]!["behavesAs"]!="claude-fixture-opus"||models[2]!["behavesAs"] is not null||
           (string?)models[3]!["maxEffort"]!="high"||classifier!="claude-fixture-classifier")
            throw new Exception("Claude Desktop API Key 模型、思考强度或分类器配置错误。");
        if (CodexEffortMenu.Offered(models)) throw new Exception("Claude 的 Ultracode 不能触发 GPT 菜单适配。");
        var gptRows = JsonNode.Parse("""
            [
                {"id":"safecode-codex-gpt-example","desktop_model_id":"safecode-claude-desktop/example",
                 "supported_effort_levels":["high","max","ultra"]},
                {"id":"safecode-codex-ultra-gpt-example","desktop_model_id":"safecode-claude-desktop-ultra/example"}
            ]
            """)!.AsArray();
        var gpt = DesktopKeyAccess.ReadModelCatalog(gptRows).Models;
        if (!CodexEffortMenu.Offered(gpt) || gpt.Count != 2 || (string?)gpt[0]!["maxEffort"] != "max"
            || gpt[1]!["maxEffort"] is not null) throw new Exception("GPT 目录没有保留原生档位及独立 Ultra 路由。");
        if (CodexEffortMenu.PrepareNativeModels(gpt,false).Count != 0 || gpt.Count != 2 ||
            CodexEffortMenu.PrepareNativeModels(models,true).Count != 0 || models.Count != names.Length)
            throw new Exception("原生开关合并误改了其他渠道或 Claude 目录。");
        var store=gpt.DeepClone().AsArray();
        var routes=CodexEffortMenu.PrepareNativeModels(store,true);
        const string normal="safecode-claude-desktop/example", ultra="safecode-claude-desktop-ultra/example";
        if (store.Count != 1 || (string?)store[0]!["name"] != normal || routes.Count != 1 ||
            routes[normal] != ultra || CodexEffortMenu.PrepareNativeModels(store,true).Count != 0)
            throw new Exception("原生开关未按当前 Key 提供的模型合并 Ultra 路由。");
        foreach (string input in new[]
        {
            """{"messages":[{"model":"abc","content":"中文"}],"model":"safecode-claude-desktop/example","output_config":{"effort":"medium"}}""",
            """{"model":"claude-sonnet","extra":{"model":"safecode-claude-desktop/example"}}""",
            """{"model":"safecode-claude-desktop/other"}""",
            """{"model":"safecode-claude-desktop/example","model":"another"}""",
            """{"model":"safecode-claude-desktop/example","some":""",
        })
        {
            using var raw=new MemoryStream(Encoding.UTF8.GetBytes(input));
            using var routed=await CodexEffortMenu.RouteAsync(raw,0,normal,routes[normal],CancellationToken.None);
            string expected=input.StartsWith("{\"messages\"",StringComparison.Ordinal) ? input.Replace(normal,ultra) : input;
            if (!routed.CanSeek || routed.Position!=0 || routed.Length!=Encoding.UTF8.GetByteCount(expected) ||
                await new StreamReader(routed).ReadToEndAsync()!=expected)
                throw new Exception("原生 GPT 切换改动了无关请求或请求长度不匹配。");
        }
        gpt[1]!["name"] = "safecode-claude-desktop-ultra/other";
        if (CodexEffortMenu.Offered(gpt) || CodexEffortMenu.PrepareNativeModels(gpt,true).Count!=0 || gpt.Count!=2)
            throw new Exception("不应配对不同 GPT 的 Ultra 路由。");
        if (typeof(DeploymentCatalog).Assembly.GetManifestResourceNames().Contains("SafeCode.CodexEffortMenu.mjs") ||
            typeof(MacSelfTest).Assembly.GetManifestResourceNames().Contains("SafeCode.CodexEffortMenu.mjs"))
            throw new Exception("Mac 客户端不应包含修改 Claude 菜单的脚本。");
        using(var transport=DesktopKeyAccess.RemoteHandler(new("https://gateway.example",new string('0',64),new string('a',43))))
            if(transport.UseProxy)throw new Exception("固定证书网关不应经过系统代理的 CONNECT 隧道。");
        foreach(var (status,body,expected) in new (HttpStatusCode,string,string)[]
        {
            (HttpStatusCode.NotFound,"<html>route not found</html>","找不到 CloudCLI 模型目录"),
            (HttpStatusCode.ServiceUnavailable,"<html>upstream busy</html>","网关或其上游暂不可用"),
            (HttpStatusCode.ServiceUnavailable,"""{"error":{"code":"cloudcli_model_catalog_unavailable"}}""","暂时无法读取 CloudCLI 模型目录"),
            (HttpStatusCode.ServiceUnavailable,"""{"error":{"code":"cloudcli_not_configured"}}""","尚未配置 CloudCLI 后端"),
            (HttpStatusCode.ServiceUnavailable,"""{"error":{"code":"cloudcli_backend_key_rejected"}}""","后端 API Key"),
            (HttpStatusCode.ServiceUnavailable,"""{"error":{"code":"cloudcli_web_auth_unavailable"}}""","网页授权不可用"),
            (HttpStatusCode.ServiceUnavailable,"""{"error":{"message":"请先在当前 VPS 配置 CloudCLI 后端。Safe Code 的 Claude Desktop 接入需要 CloudCLI。"}}""","尚未配置 CloudCLI 后端"),
            (HttpStatusCode.Forbidden,"""{"error":{"code":"public_gateway_disabled"}}""","公网网关未启用"),
            (HttpStatusCode.Unauthorized,"{}","已过期或已撤销"),
        })
        {
            using var rejected=new HttpResponseMessage(status){Content=new StringContent(body)};
            var error=await DesktopKeyAccess.ModelCatalogErrorAsync(rejected,CancellationToken.None);
            if(error.StatusCode!=status||!error.Message.Contains(expected,StringComparison.Ordinal))
                throw new Exception("模型目录验证未保留错误类型。");
        }
        Console.WriteLine("MAC_GATEWAY_MODEL_CATALOG_ERRORS_DISTINCT_OK");
        Console.WriteLine("MAC_PINNED_GATEWAY_DIRECT_TRANSPORT_OK");
        var setupFailure=new SshSetupConnectionException("上传部署模块",new SocketException((int)SocketError.ConnectionReset));
        if(!ConnectionErrors.CanRetry(setupFailure)||!ConnectionErrors.Describe(setupFailure).Contains("SSH 已通过认证",StringComparison.Ordinal)
            || DiagnosticTrace.ErrorKind(setupFailure)!="network_error")
            throw new Exception("SSH 认证后断开仍被显示为登录前连接失败。");
        Console.WriteLine("MAC_SSH_AUTHENTICATED_FAILURE_DISTINCT_OK");
        Console.WriteLine("MAC_CLAUDE_PROFILE_CHAT_AND_CLASSIFIER_CONFIGURATION_OK");
        var stopScope = Guid.NewGuid();
        var stopStart = DateTimeOffset.UtcNow;
        var stopTranscript = Path.GetTempFileName();
        try
        {
            string StopRecord(Guid session, DateTimeOffset timestamp, string role, string text) =>
                JsonSerializer.Serialize(new
                {
                    type = role, sessionId = session, timestamp,
                    message = new { role, content = new[] { new { type = "text", text } } }
                });
            const string marker = "[Request interrupted by user]";
            File.WriteAllLines(stopTranscript,
            [
                StopRecord(stopScope, stopStart.AddSeconds(-1), "user", marker),
                StopRecord(Guid.NewGuid(), stopStart, "user", marker),
                StopRecord(stopScope, stopStart, "assistant", marker)
            ]);
            if (DesktopKeyAccess.TranscriptHasInterrupt(stopTranscript, stopScope, stopStart))
                throw new Exception("无匹配的用户中断记录时不应停止云端任务。");
            File.AppendAllLines(stopTranscript, [StopRecord(stopScope, stopStart, "user", marker)]);
            if (!DesktopKeyAccess.TranscriptHasInterrupt(stopTranscript, stopScope, stopStart))
                throw new Exception("未识别当前会话的用户中断记录。");
            Console.WriteLine("MAC_CLAUDE_EXPLICIT_STOP_MARKER_OK");
        }
        finally
        {
            File.Delete(stopTranscript);
        }
        string profileTest = Directory.CreateTempSubdirectory("safecode-mac-profile-").FullName;
        try
        {
            string library = Path.Combine(profileTest, "configLibrary");
            string sealedId = Guid.NewGuid().ToString("D");
            string tokenId = Guid.NewGuid().ToString("D");
            string otherId = Guid.NewGuid().ToString("D");
            var meta = new JsonObject
            {
                ["appliedId"] = sealedId,
                ["entries"] = new JsonArray(
                    new JsonObject { ["id"] = sealedId, ["name"] = "SafeCode SSH" },
                    new JsonObject { ["id"] = tokenId, ["name"] = "SafeCode SSH" },
                    new JsonObject { ["id"] = otherId, ["name"] = "SafeCode SSH" })
            };
            var profile = new JsonObject
            {
                ["inferenceGatewayBaseUrl"] = "http://127.0.0.1:18899",
                ["inferenceGatewayApiKey"] = "__sealed__:v1:fixture-only",
                ["inferenceProvider"] = "gateway",
                ["inferenceGatewayAuthScheme"] = "bearer",
                ["inferenceCredentialKind"] = "static",
                ["deploymentDisplayName"] = "SafeCode"
            };
            void WriteProfile(string id) => DesktopKeyAccess.WriteProfileFile(
                Path.Combine(library,id+".json"), JsonSerializer.SerializeToUtf8Bytes(profile));
            WriteProfile(sealedId);
            profile["inferenceGatewayApiKey"] = "fixture-local-token";
            WriteProfile(tokenId);
            profile["inferenceGatewayBaseUrl"] = "https://other.example";
            WriteProfile(otherId);
            using var access = new DesktopKeyAccess(profileTest,LocalSecrets.Protect,LocalSecrets.Unprotect,library);
            string originalMeta = meta.ToJsonString();
            void SaveBetaState(string id, int port)
            {
                var state = new { Server = new { Host = "gateway.example" }, Id = id, Token = "fixture-local-token", Port = port };
                DesktopKeyAccess.WriteProfileFile(Path.Combine(profileTest,"desktop-ssh.aes"),
                    LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(state)));
            }
            access.RemoveLegacyMacProfiles(meta,library);
            SaveBetaState(sealedId, 18900);
            access.RemoveLegacyMacProfiles(meta,library);
            if(meta.ToJsonString()!=originalMeta)throw new Exception("缺少匹配的本机状态时改动了旧配置。");
            SaveBetaState(tokenId, 18899);
            access.RemoveLegacyMacProfiles(meta,library);
            if((string?)meta["appliedId"]!=sealedId || meta["entries"]!.AsArray().Count!=2 ||
                meta["entries"]!.AsArray().Any(entry=>(string?)entry?["id"]==tokenId))
                throw new Exception("迁移明文配置时误动了同名加密配置。");
            SaveBetaState(sealedId, 18899);
            access.RemoveLegacyMacProfiles(meta,library);
            if ((string?)meta["appliedId"]!="" || (string?)meta["entries"]!.AsArray().Single()!["id"]!=otherId)
                throw new Exception("未迁移有匹配本机记录的加密 SSH 配置。");
            Console.WriteLine("MAC_LEGACY_SSH_PROFILE_MIGRATION_OK");

            var savedKey = new
            {
                Remote = new PublicGatewayTicket("https://gateway.example", new string('0',64), new string('a',43)),
                Local = "fixture-local-token", Port = 18899, Profile = tokenId, Previous = otherId
            };
            DesktopKeyAccess.WriteProfileFile(Path.Combine(profileTest,"desktop-key.state"),
                LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(savedKey,new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            string metaPath = Path.Combine(library,"_meta.json");
            string activePath = Path.Combine(library,tokenId+".json");
            string otherPath = Path.Combine(library,otherId+".json");
            string otherContents = File.ReadAllText(otherPath);
            meta["appliedId"] = otherId;
            DesktopKeyAccess.WriteProfileFile(metaPath,JsonSerializer.SerializeToUtf8Bytes(meta));
            try
            {
                DesktopKeyAccess.PrepareProfile(library,tokenId,18899,"fixture-local-token");
                throw new Exception("启动时接受了非当前 SafeCode 配置。");
            }
            catch(InvalidOperationException){}
            if (File.ReadAllText(otherPath)!=otherContents || JsonNode.Parse(File.ReadAllText(activePath))?["codeDefaultPermissionMode"]!=null)
                throw new Exception("打开 Claude Desktop 时改写了非当前 Safe Code 配置。");
            meta["appliedId"] = tokenId;
            meta["entries"]!.AsArray().Add(new JsonObject { ["id"] = tokenId, ["name"] = "SafeCode" });
            DesktopKeyAccess.WriteProfileFile(metaPath,JsonSerializer.SerializeToUtf8Bytes(meta));
            DesktopKeyAccess.PrepareProfile(library,tokenId,18899,"fixture-local-token");
            string prepared = File.ReadAllText(activePath);
            var preparedProfile = JsonNode.Parse(prepared);
            if ((string?)preparedProfile?["codeDefaultPermissionMode"]!="auto" ||
                (bool?)preparedProfile?["inferenceGatewayAutoModeServerChecks"] != false ||
                (bool?)preparedProfile?["autoModeEnabled"] != true ||
                (string?)preparedProfile?["inferenceGatewayApiKey"]!="fixture-local-token")
                throw new Exception("打开 Claude Desktop 前未保留原接入并设为 Auto。");
            DesktopKeyAccess.PrepareProfile(library,tokenId,18899,"fixture-local-token");
            if (File.ReadAllText(activePath)!=prepared)
                throw new Exception("重复打开 Claude Desktop 改写了相同配置。");
            Console.WriteLine("MAC_CLAUDE_LAUNCH_AUTO_DEFAULT_OK");
        }
        finally { Directory.Delete(profileTest, true); }
        using (var client = new HttpClient(new HistoryRetryFixture()) { BaseAddress = new Uri("https://history.invalid") })
        using (var history = await DesktopWebHistory.GetAsync(client,"/v1/desktop-history",false,CancellationToken.None))
        {
            if (history?.RootElement.GetProperty("developer").GetBoolean() != true)
                throw new Exception("历史同步重试后没有读到原响应。");
        }
        Console.WriteLine("MAC_HISTORY_RETRIES_TRANSIENT_READS_OK");
        CheckMirroredHistoryMigration();
        await CheckSelectedLegacyHistory();
        CheckColdLaunchRecoveredTurn();
        await CheckDeviceRecoveryAsync();
        await CheckDeviceReturnPathAsync();
        await CheckDeviceReturnPathAcrossNetworkChangeAsync();
        await CheckConcurrentReturnFailureAsync();
        await CheckHistoryPrefetchAsync();
        await CheckPartialHistoryAsync();
        await CheckScopedMirrorCleanupAsync();
        await CheckKeyHistoryAsync();
        var desktop = new MacClients.DesktopEndpoint("203.0.113.24", 3389, "workspace", new('A', 64));
        var dynamic = MacClients.DesktopSettings(desktop, new(2560,1600), RdpResizeMode.Dynamic, true);
        if (!dynamic.Contains("full address:s:203.0.113.24:3389") || !dynamic.Contains("username:s:workspace") ||
            !dynamic.Contains("screen mode id:i:2") || !dynamic.Contains("dynamic resolution:i:1") ||
            dynamic.Any(line => line.Contains("fixture password", StringComparison.Ordinal)))
            throw new Exception("Mac 公网 RDP 地址、凭据或动态分辨率参数错误。");
        var scaled = MacClients.DesktopSettings(desktop, new(1920,1080), RdpResizeMode.Scale, false);
        if (!scaled.Contains("smart sizing:i:1") || !scaled.Contains("dynamic resolution:i:0") || !scaled.Contains("screen mode id:i:1"))
            throw new Exception("Mac RDP 固定分辨率缩放参数错误。");
        Console.WriteLine("MAC_PUBLIC_RDP_SETTINGS_OK");
        Console.WriteLine("MAC_AES_GCM_TAMPER_SHELL_QUOTING_AND_PLATFORM_UPDATE_SELECTION_OK");
        string folder=Directory.CreateTempSubdirectory("safecode-host-resume-").FullName;
        try
        {
            var saved=new GatewayPreference(true,"vps.example",2222,"operator","SHA256:fixture");
            var settings=new ConnectionSettings("vps.example","operator","fixture",2222);
            string preference=Path.Combine(folder,"host-control-resume.aes");
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new{Server=saved,WorkspaceUser="work",Alias="fixture",Client=new string('a',20)});
            DesktopKeyAccess.WriteProfileFile(preference,LocalSecrets.Protect(bytes));
            using var host=new MacHostControl(folder);
            if(!host.CanResume(settings)||host.CanResume(settings with{Port=22})||
                host.CanResume(settings with{Username="another"})||host.CanResume(settings with{Host="different.example"})||
                saved.Matches(settings,"SHA256:different"))
                throw new Exception("本机控制的恢复范围有误。");
            await host.SuspendAsync(CancellationToken.None);
            if(!host.CanResume(settings))throw new Exception("安全退出丢失本机控制恢复设置。");
            await host.DisableAsync(CancellationToken.None);
            if(host.CanResume(settings)||File.Exists(preference))throw new Exception("停用后保留了本机控制授权。");
            Console.WriteLine("MAC_HOST_CONTROL_RESUME_SCOPE_AND_OPT_OUT_OK");
        }
        finally{Directory.Delete(folder,true);}
    }

    private static async Task CheckSelectedLegacyHistory()
    {
        string directory = Directory.CreateTempSubdirectory("safecode-legacy-history-").FullName;
        try
        {
            string account = Guid.NewGuid().ToString(), organization = Guid.NewGuid().ToString();
            string root = Path.Combine(directory, "claude-code-sessions", account);
            string legacy = Path.Combine(root, "00000000-0000-0000-0000-000000000001");
            string current = Path.Combine(root, organization);
            Directory.CreateDirectory(Path.Combine(legacy, "imported-staging"));
            File.WriteAllText(Path.Combine(directory, "config.json"), JsonSerializer.Serialize(new { lastKnownAccountUuid = account }));
            var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid().ToString()).ToArray();
            string FileFor(string dir, string id) => Path.Combine(dir, $"local_{id}.json");
            string transcript = Path.Combine(legacy, "imported-staging", "old.jsonl");
            File.WriteAllText(transcript, "fixture transcript");
            foreach (string id in ids)
                File.WriteAllText(FileFor(legacy,id), JsonSerializer.Serialize(new {
                    title = id, cliSessionId = id, stagedTranscriptPath = id == ids[0] ? transcript : null }));
            var original = File.ReadAllBytes(FileFor(legacy,ids[0]));
            File.WriteAllText(Path.Combine(directory, "desktop-history-organization"), organization);
            using var access = new DesktopKeyAccess(directory, LocalSecrets.Protect, LocalSecrets.Unprotect, Path.Combine(directory, "configLibrary"));
            async Task<DesktopLegacyHistory.Listing> List() => (DesktopLegacyHistory.Listing)await access.LegacyHistoryAsync(null, [], CancellationToken.None);
            async Task<DesktopLegacyHistory.Result> Restore(string context, string[] selection) =>
                (DesktopLegacyHistory.Result)await access.LegacyHistoryAsync(context, selection, CancellationToken.None);
            var list = await List();
            if (list.Context == null || list.Sessions.Count != 7) throw new Exception("旧会话列表与原目录不一致。");
            var restored = await Restore(list.Context, ids[..2]);
            var recovered = JsonNode.Parse(File.ReadAllText(FileFor(current,ids[0])))!;
            var staged = recovered["stagedTranscriptPath"]!.GetValue<string>();
            if (restored.Restored != 2 || restored.Skipped != 0 || (string?)recovered["permissionMode"] != "auto" || Path.GetDirectoryName(staged) != Path.Combine(current,"imported-staging") ||
                File.ReadAllText(staged) != File.ReadAllText(transcript) || !original.SequenceEqual(File.ReadAllBytes(FileFor(legacy,ids[0]))) ||
                File.Exists(FileFor(current,ids[2])) || (await List()).Sessions.Count != 5)
                throw new Exception("选定会话、暂存记录或原文件恢复结果错误。");
            File.WriteAllText(FileFor(current,ids[1]), "existing");
            if ((await Restore(list.Context, ids[..2])).Skipped != 2 ||
                File.ReadAllText(FileFor(current,ids[1])) != "existing") throw new Exception("重复恢复覆盖已有会话。");
            File.WriteAllText(Path.Combine(directory, "config.json"), JsonSerializer.Serialize(new { lastKnownAccountUuid = Guid.NewGuid() }));
            try { await Restore(list.Context, [ids[2]]); }
            catch (InvalidOperationException)
            {
                Console.WriteLine("LEGACY_HISTORY_SEVEN_LISTED_TWO_RESTORED_ACCOUNT_CHANGE_REJECTED");
                return;
            }
            throw new Exception("账户切换后仍恢复了旧选择。");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void CheckMirroredHistoryMigration()
    {
        using var directory = new TempMirrorDirectory();
        var scope = Guid.NewGuid().ToString("D");
        var staged = Path.Combine(directory.Path,scope+".jsonl");
        var meta = Path.Combine(directory.Path,"local_"+scope+".json");
        string user = Guid.NewGuid().ToString("D"), tool = Guid.NewGuid().ToString("D"), assistant = Guid.NewGuid().ToString("D");
        string Line(string id, string? parent, string role, object content) => JsonSerializer.Serialize(new {
            uuid=id,parentUuid=parent,sessionId=scope,type=role,userType="external",
            message=new {id="msg_"+id.Replace("-",""),role,content,stop_reason="end_turn",usage=new {input_tokens=0,output_tokens=0}}
        });
        File.WriteAllLines(staged,new[] {
            Line(user,null,"user","Keep this user message."),
            Line(tool,user,"assistant",new[] {new {type="text",text="**TaskStop**\n{\"isError\":false,\"toolUseResult\":{}}"}}),
            Line(assistant,tool,"assistant",new[] {new {type="text",text="Keep this answer."}})
        });
        File.WriteAllText(meta,JsonSerializer.Serialize(new {permissionMode="default",completedTurns=3,lastAssistantUuid=assistant}));
        DesktopWebHistory.MigrateMirror(meta,directory.Path,scope,directory.Path);
        var frames = File.ReadLines(staged).Select(row=>JsonNode.Parse(row)!).ToArray();
        var updated = JsonNode.Parse(File.ReadAllText(meta))!;
        if (frames.Length != 2 || (string?)frames[1]["uuid"] != assistant ||
            (string?)frames[1]["parentUuid"] != user || (string?)updated["permissionMode"] != "default" ||
            (int?)updated["completedTurns"] != 3)
            throw new Exception("历史更新未保留原消息、会话信息及手动权限模式。");
        Console.WriteLine("MAC_MIRRORED_HISTORY_HIDES_TOOLS_AND_PRESERVES_TURNS_OK");
    }

    private static void CheckColdLaunchRecoveredTurn()
    {
        using var directory = new TempMirrorDirectory();
        string cwd = Path.Combine(directory.Path,"Workspace"), scope = Guid.NewGuid().ToString("D");
        string project = Path.Combine(directory.Path,System.Text.RegularExpressions.Regex.Replace(cwd,@"[^A-Za-z0-9]","-"));
        Directory.CreateDirectory(project);
        string transcript = Path.Combine(project,scope+".jsonl"), metadata = Path.Combine(directory.Path,"local_"+scope+".json");
        string user = Guid.NewGuid().ToString("D"), assistant = Guid.NewGuid().ToString("D");
        const string text = "Fixture question with no reply";
        long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string prompt = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        File.WriteAllText(metadata,JsonSerializer.Serialize(new { cliSessionId=scope,cwd }));
        string userFrame = JsonSerializer.Serialize(new {
            type="user",uuid=user,sessionId=scope,timestamp=DateTimeOffset.FromUnixTimeMilliseconds(started-100),
            message=new { role="user",content=text }
        })+"\n";
        File.WriteAllText(transcript,userFrame);
        using var mismatch = JsonDocument.Parse(JsonSerializer.Serialize(new {
            messages=Array.Empty<object>(),resume=new { id=assistant,prompt=new string('0',64),started,
                timestamp=started+3000,text="Recovered reply." }
        }));
        if (DesktopWebHistory.ApplyFollowups(mismatch.RootElement,metadata,directory.Path) != 0)
            throw new Exception("恢复错误提示词的任务。");
        using var receipt = JsonDocument.Parse(JsonSerializer.Serialize(new {
            messages=Array.Empty<object>(),resume=new { id=assistant,prompt,started,timestamp=started+3000,text="Recovered reply." }
        }));
        if (DesktopWebHistory.ApplyFollowups(receipt.RootElement,metadata,directory.Path) != 1 ||
            DesktopWebHistory.ApplyFollowups(receipt.RootElement,metadata,directory.Path) != 0)
            throw new Exception("重开回填失败或重复写入。");
        using var reply = JsonDocument.Parse(File.ReadLines(transcript).Last());
        var frame = reply.RootElement;
        if (frame.GetProperty("parentUuid").GetString() != user ||
            frame.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString() != "Recovered reply.")
            throw new Exception("恢复结果未进入原对话。");
        string partial = Guid.NewGuid().ToString("D");
        File.WriteAllText(transcript,userFrame+JsonSerializer.Serialize(new {
            type="assistant",uuid=partial,parentUuid=user,sessionId=scope,
            message=new { role="assistant",content=new[]{new {type="text",text="Recovered "}} }
        })+"\n");
        if (DesktopWebHistory.ApplyFollowups(receipt.RootElement,metadata,directory.Path) != 1)
            throw new Exception("重开后未接上已保存的部分回复。");
        using var finished = JsonDocument.Parse(File.ReadLines(transcript).Last());
        if (File.ReadLines(transcript).Count() != 2 ||
            finished.RootElement.GetProperty("uuid").GetString() != partial ||
            finished.RootElement.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString() != "Recovered reply.")
            throw new Exception("接续部分回复时生成了重复消息。");
        Console.WriteLine("MAC_COLD_LAUNCH_RECOVERED_TURN_OK");
    }

    private sealed class TempMirrorDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("safecode-mirror-format-").FullName;
        public void Dispose() => Directory.Delete(Path,true);
    }

    private sealed class DeviceRecoveryFixture(string code, bool stillOffline) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.Headers.GetValues("X-SafeCode-Desktop-Turn").Single() != "fixture-turn" ||
                await request.Content!.ReadAsStringAsync(ct) != "same request bytes")
                throw new Exception("重连后的请求内容或回合标识有变化。");
            if (Calls == 2 && !stillOffline) return new HttpResponseMessage(HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { error = new { code } }))
            };
        }
    }

    private static async Task CheckDeviceRecoveryAsync()
    {
        foreach (var (code,renewFails,stillOffline,expectedRequests) in new[]
        {
            ("device_offline",false,false,2), ("device_offline",true,false,1),
            ("device_offline",false,true,2), ("device_state_unavailable",false,false,1)
        })
        {
            using var handler = new DeviceRecoveryFixture(code,stillOffline);
            using var client = new HttpClient(handler);
            int checks = 0;
            var device = new DesktopKeyAccess.DevicePath(() => null,(force,ct) =>
            {
                if (!force) throw new Exception("设备离线后的重连未强制验证。");
                checks++;
                return renewFails ? Task.FromException(new IOException("fixture offline")) : Task.CompletedTask;
            });
            using var body = new MemoryStream("same request bytes"u8.ToArray());
            using var request = new HttpRequestMessage(HttpMethod.Post,"https://fixture.invalid/v1/messages");
            request.Content = new StreamContent(body);
            request.Headers.Add("X-SafeCode-Desktop-Turn","fixture-turn");
            using var response = await DesktopKeyAccess.SendWithDeviceRecoveryAsync(client,request,
                new DesktopKeyAccess.RelayConnection(device,null),body,CancellationToken.None);
            bool success = expectedRequests == 2 && !stillOffline;
            if (handler.Calls != expectedRequests || checks != (code=="device_offline"?1:0) ||
                response.IsSuccessStatusCode != success)
                throw new Exception("设备回连后错误地重发了请求或丢失了网关结果。");
        }
        Console.WriteLine("DEVICE_OFFLINE_EXACT_RETRY_OK");
    }

    private static async Task CheckDeviceReturnPathAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var lease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int connected = 0, checks = 0;
        var returnPath = new DeviceReturnPath(_ =>
        {
            lease.TrySetResult();
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ready = true }));
        }, async token =>
        {
            if(Volatile.Read(ref connected)==0)throw new Exception("续租前就开始验证 SSH。");
            Interlocked.Increment(ref checks);
            verification.TrySetResult();
            await finish.Task.WaitAsync(token);
            return "verified";
        }, () => Volatile.Read(ref connected)==1, () => false, deadline.Token);

        var first = returnPath.EnsureAsync(true,deadline.Token);
        await lease.Task.WaitAsync(deadline.Token);
        await Task.Delay(300,deadline.Token);
        returnPath.Invalidate();
        Volatile.Write(ref connected,1);
        await verification.Task.WaitAsync(deadline.Token);
        var next = returnPath.EnsureAsync(true,deadline.Token);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var waiting = returnPath.EnsureAsync(true,canceled.Token);
        int generation = returnPath.Generation;
        canceled.Cancel();
        try
        {
            await waiting;
            throw new Exception("取消的验证等待仍然成功。");
        }
        catch(OperationCanceledException) when(canceled.IsCancellationRequested) { }

        finish.SetResult();
        await Task.WhenAll(first,next);
        if(checks!=1 || generation!=returnPath.Generation || returnPath.Problem!=null)
            throw new Exception("并发请求没有共用已恢复的 SSH 回连验证。");
        await returnPath.EnsureAsync(true,deadline.Token);
        if(checks!=2)throw new Exception("后续的强制验证没有重新检查 SSH。");
        Console.WriteLine("DEVICE_RETURN_RENEWS_BEFORE_TRANSPORT_AND_SHARES_VERIFICATION_OK");
    }

    private static async Task CheckDeviceReturnPathAcrossNetworkChangeAsync()
    {
        foreach(var (interrupted,unstable) in new[]{(false,false),(true,false),(false,true)})
        {
            int leases=0, checks=0;
            DeviceReturnPath? path=null;
            path=new DeviceReturnPath(_ =>
            {
                leases++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new {ready=true}));
            }, _ =>
            {
                if(++checks==1 || unstable)
                {
                    path!.Invalidate();
                    return interrupted ? Task.FromException<string>(new IOException("fixture disconnected"))
                                       : Task.FromResult("stale");
                }
                return Task.FromResult("current");
            },() => true,() => false,CancellationToken.None);
            try
            {
                await path.EnsureAsync(true,CancellationToken.None);
                if(unstable || path.Problem!=null || path.Command!="current")
                    throw new Exception("网络切换后接受了旧的 SSH 验证。");
            }
            catch(InvalidOperationException) when(unstable)
            {
                if(path.Problem==null || path.Command!="")
                    throw new Exception("持续切换网络时保留了失效的设备授权。");
            }
            if(leases!=2 || checks!=2)throw new Exception("网络切换后没有在原限时内重新验证一次。");
        }
        Console.WriteLine("DEVICE_RETURN_NETWORK_CHANGE_RECHECKS_ONCE_AND_REJECTS_STALE_PROOF_OK");
    }

    private sealed class HistoryRetryFixture : HttpMessageHandler
    {
        private int attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            ++attempts switch
            {
                1 => throw new HttpRequestException(HttpRequestError.ConnectionError,"Fixture connection reset"),
                2 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)),
                3 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content=new StringContent("{\"developer\":true}") }),
                _ => throw new InvalidOperationException("Too many history requests")
            };
    }

    private static async Task CheckConcurrentReturnFailureAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int leases=0, checks=0;
        var path=new DeviceReturnPath(_ =>
        {
            leases++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new {ready=true}));
        }, async _ =>
        {
            if (++checks != 1) return "recovered";
            await release.Task;
            throw new IOException("Synthetic SSH failure");
        },() => true,() => false,CancellationToken.None);

        var requests=Enumerable.Range(0,4).Select(_ => path.EnsureAsync(true,CancellationToken.None)).ToArray();
        release.SetResult();
        try
        {
            await Task.WhenAll(requests);
            throw new Exception("回连失败的请求继续执行。");
        }
        catch (InvalidOperationException) when (requests.All(request => request.IsFaulted)) { }
        if (leases!=1 || checks!=1)
            throw new Exception("并发请求没有共用同一次失败的回连验证。");
        await path.EnsureAsync(true,CancellationToken.None);
        if (leases!=2 || checks!=2 || path.Command!="recovered" || path.Problem!=null)
            throw new Exception("后续请求无法重新验证已恢复的回连。");
        Console.WriteLine("DEVICE_RETURN_CONCURRENT_FAILURE_IS_SHARED_AND_LATER_RETRY_RECOVERS_OK");
    }

    private static async Task CheckHistoryPrefetchAsync()
    {
        using var directory = new TempMirrorDirectory();
        string userData=Path.Combine(directory.Path,"Claude"), data=Path.Combine(directory.Path,"SafeCode");
        string account=Guid.NewGuid().ToString("D"), organization=Guid.NewGuid().ToString("D");
        Directory.CreateDirectory(userData);
        File.WriteAllText(Path.Combine(userData,"config.json"),JsonSerializer.Serialize(new {lastKnownAccountUuid=account}));
        var fixture=new HistoryPrefetchFixture();
        using var client=new HttpClient(fixture){BaseAddress=new Uri("http://fixture.test")};
        async Task Fetch() => await DesktopWebHistory.PrefetchAsync(client,userData,data,organization,LocalSecrets.Protect,CancellationToken.None);
        await Fetch();
        await Fetch();
        if(fixture.Downloads!=1 || Directory.Exists(Path.Combine(userData,"claude-code-sessions")))
            throw new Exception("后台缓存重复下载或提前写入了 Claude 会话。");
        var cache=Directory.GetFiles(data,"*.aes",SearchOption.AllDirectories).Single();
        if(Encoding.UTF8.GetString(File.ReadAllBytes(cache)).Contains("Stored fixture",StringComparison.Ordinal))
            throw new Exception("后台会话缓存未加密。");
        await DesktopWebHistory.SyncAsync(client,userData,data,organization,"claude-fixture",CancellationToken.None,LocalSecrets.Unprotect);
        if(fixture.Downloads!=1 || Directory.GetFiles(userData,"*.jsonl",SearchOption.AllDirectories).Length!=1)
            throw new Exception("冷启动未复用缓存或错误导入了会话。");
        var sessionRoot=Path.Combine(userData,"claude-code-sessions",account,organization);
        var imported=Directory.GetFiles(sessionRoot,"local_*.json").Single();
        var local=JsonNode.Parse(File.ReadAllBytes(imported))!.AsObject();
        if((string?)local["permissionMode"]!="auto") throw new Exception("新同步的网页会话未默认使用 Auto。");
        local["permissionMode"]="plan";
        DesktopKeyAccess.WriteProfileFile(imported,JsonSerializer.SerializeToUtf8Bytes(local));
        async Task SyncAndCheckPlan()
        {
            await DesktopWebHistory.SyncAsync(client,userData,data,organization,"claude-fixture",CancellationToken.None,LocalSecrets.Unprotect);
            if((string?)JsonNode.Parse(File.ReadAllBytes(imported))!["permissionMode"]!="plan")
                throw new Exception("同步覆盖了用户选择的计划模式。");
        }
        await SyncAndCheckPlan();
        fixture.Updated++;
        await Fetch();
        await SyncAndCheckPlan();
        // A cold launch with no pending replies must ignore unrelated metadata still being written.
        File.WriteAllText(Path.Combine(sessionRoot,"local_incomplete.json"),"{");
        await DesktopWebHistory.SyncFollowupsAsync(client,userData,organization,CancellationToken.None);
        fixture.Developer=false;
        await Fetch();
        if(Directory.GetFiles(data,"*.aes",SearchOption.AllDirectories).Length!=0)
            throw new Exception("关闭开发者模式后未清理缓存。");
        Console.WriteLine("MAC_HISTORY_BACKGROUND_PREFETCH_AND_COLD_REUSE_OK");
    }

    private sealed class HistoryPrefetchFixture : HttpMessageHandler
    {
        private readonly string project=Guid.NewGuid().ToString("D"), scope=Guid.NewGuid().ToString("D"),
            session=Guid.NewGuid().ToString("D"), busy=Guid.NewGuid().ToString("D"), busyScope=Guid.NewGuid().ToString("D");
        internal bool Developer = true;
        internal int Downloads;
        internal long Updated=1700000000000;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var prefetch=request.Headers.Contains("X-SafeCode-History-Prefetch");
            var path=request.RequestUri!.AbsolutePath;
            object result;
            if(path=="/v1/desktop-followups") result=new {scopes=Array.Empty<string>()};
            else if(path=="/v1/desktop-history")
            {
                var sessions=new[]{new {id=session,scope,title="Fixture",updated=Updated,count=1},
                    new {id=busy,scope=busyScope,title="Busy",updated=1700000000001,count=1}};
                result=new {developer=Developer,deferredSessions=new[]{busy},
                    projects=new[]{new {id=project,name="Fixture",sessions=prefetch?sessions:sessions[..1]}}};
            }
            else
            {
                if(!prefetch || !path.EndsWith("/"+session,StringComparison.Ordinal))
                    throw new Exception("未使用后台缓存，或试图读取运行中的会话。");
                Downloads++;
                result=new {scope,messages=new[]{new {role="assistant",kind="text",content="Stored fixture"}}};
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {Content=new StringContent(JsonSerializer.Serialize(result))});
        }
    }

    private static async Task CheckPartialHistoryAsync()
    {
        using var directory=new TempMirrorDirectory();
        string userData=Path.Combine(directory.Path,"Claude"), data=Path.Combine(directory.Path,"SafeCode");
        string account=Guid.NewGuid().ToString("D"), organization=Guid.NewGuid().ToString("D");
        Directory.CreateDirectory(userData);
        File.WriteAllText(Path.Combine(userData,"config.json"),JsonSerializer.Serialize(new {lastKnownAccountUuid=account}));
        var fixture=new PartialHistoryFixture();
        using var client=new HttpClient(fixture){BaseAddress=new Uri("https://history.invalid")};
        Task Sync() => DesktopWebHistory.SyncAsync(client,userData,data,organization,"claude-fixture",CancellationToken.None);
        string sessionRoot=Path.Combine(userData,"claude-code-sessions",account,organization);
        string previousProject=Path.Combine(data,"CloudCLI Projects",organization,fixture.PreviousProject,"Fixture");
        string Record(string scope) => Path.Combine(sessionRoot,"local_"+scope+".json");

        await Sync();
        var prior=await File.ReadAllBytesAsync(Record(fixture.Scopes[0]));
        File.Delete(Path.Combine(sessionRoot,"safecode-web-projects.json"));
        fixture.Phase=4;
        try
        {
            await Sync();
            throw new Exception("所有会话读取失败时仍报告同步成功。");
        }
        catch(HttpRequestException error) when(error.StatusCode==HttpStatusCode.ServiceUnavailable &&
            error.Message.Contains("历史索引",StringComparison.Ordinal)) { }
        if(!File.ReadAllBytes(Record(fixture.Scopes[0])).SequenceEqual(prior))
            throw new Exception("所有会话暂不可读时清除了原有历史。");
        fixture.Phase=1;
        await Sync();
        if(!Directory.Exists(previousProject) || !File.ReadAllBytes(Record(fixture.Scopes[0])).SequenceEqual(prior)
            || !File.Exists(Record(fixture.Scopes[1])) || File.Exists(Record(fixture.Scopes[2])))
            throw new Exception("部分历史失败时未保留旧项目与会话或未同步可用会话。");
        fixture.Phase=2;
        await Sync();
        if(!File.Exists(Record(fixture.Scopes[2])) || File.Exists(Record(fixture.Scopes[0])) || Directory.Exists(previousProject))
            throw new Exception("历史恢复后未重试失败会话或未应用完整列表。");
        fixture.Phase=3;
        try
        {
            await Sync();
            throw new Exception("网页授权失效时仍通过同步。");
        }
        catch(HttpRequestException error) when(error.Message.Contains("网页授权不可用",StringComparison.Ordinal))
        {
            if(fixture.AuthorizationFailures!=1)throw new Exception("已确认的网页授权失败不应反复请求。");
        }
        Console.WriteLine("MAC_PARTIAL_HISTORY_PRESERVES_PRIOR_RECORDS_AND_RETRIES_OK");
    }

    private sealed class PartialHistoryFixture : HttpMessageHandler
    {
        private readonly string project=Guid.NewGuid().ToString("D");
        private readonly string[] sessions=Enumerable.Range(0,3).Select(_=>Guid.NewGuid().ToString("D")).ToArray();
        internal string PreviousProject { get; }=Guid.NewGuid().ToString("D");
        internal string[] Scopes { get; }=Enumerable.Range(0,3).Select(_=>Guid.NewGuid().ToString("D")).ToArray();
        internal int Phase, AuthorizationFailures;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath;
            object body;
            if(path=="/v1/desktop-history")
            {
                if(!request.Headers.Contains("X-SafeCode-History-Partial"))throw new Exception("缺少部分同步协议声明。");
                if(Phase==3)
                {
                    AuthorizationFailures++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        {Content=new StringContent("""{"error":{"code":"cloudcli_web_auth_unavailable"}}""")});
                }
                var included=Phase==0 ? new[]{0} : new[]{1,2};
                body=new {developer=true,partial=Phase==1,removedScopes=new[]{Scopes[0]},
                    projects=new[]{new {id=Phase==0?PreviousProject:project,name="Fixture",sessions=included.Select(i=>new
                    {id=sessions[i],scope=Scopes[i],title="Fixture",updated=1700000000000,count=1})}}};
            }
            else
            {
                int index=Array.IndexOf(sessions,path.Split('/')[^1]);
                if(Phase==4) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {Content=new StringContent("""{"error":{"code":"cloudcli_history_read_failed"}}""")});
                if(Phase==1 && index==2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                body=new {scope=Scopes[index],messages=new[]{new {role="assistant",kind="text",content="Stored fixture"}}};
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {Content=new StringContent(JsonSerializer.Serialize(body))});
        }
    }

    private static async Task CheckScopedMirrorCleanupAsync()
    {
        using var directory=new TempMirrorDirectory();
        var userData=Path.Combine(directory.Path,"Claude");
        var data=Path.Combine(directory.Path,"SafeCode");
        var account=Guid.NewGuid().ToString("D");
        var org=Guid.NewGuid().ToString("D");
        var source=Guid.NewGuid().ToString("D");
        var nextSource=Guid.NewGuid().ToString("D");
        var root=Directory.CreateDirectory(Path.Combine(userData,"claude-code-sessions",account,org)).FullName;
        var actual=Directory.CreateDirectory(Path.Combine(directory.Path,"Actual")).FullName;
        var fixture=new ScopedMirrorFixture(actual);
        using var client=new HttpClient(fixture){BaseAddress=new Uri("https://history.invalid")};
        string Record(string scope) => Path.Combine(root,"local_"+scope+".json");
        var original=Record(Guid.NewGuid().ToString("D"));
        var native=JsonSerializer.SerializeToUtf8Bytes(new {cliSessionId=fixture.NativeCli});
        File.WriteAllBytes(original,native);
        File.WriteAllText(Path.Combine(root,"deleted_"+fixture.Deleted),"1796660000000");
        File.WriteAllText(Path.Combine(userData,"config.json"),JsonSerializer.Serialize(new {lastKnownAccountUuid=account}));
        Task Sync(string key) => DesktopWebHistory.SyncAsync(client,userData,data,org,"claude-fixture",
            CancellationToken.None,source:key);
        await Sync(source);
        if (!File.Exists(Record(fixture.Mirror)) || File.Exists(Record(fixture.Duplicate)) ||
            File.Exists(Record(fixture.Deleted)) || Directory.Exists(Path.Combine(data,"CloudCLI Projects")))
            throw new Exception("镜像重复导入、恢复了删除的会话，或为真实目录创建了占位项目。");
        fixture.Next=true;
        fixture.Partial=true;
        await Sync(nextSource);
        if (!File.Exists(Record(fixture.Mirror)))
            throw new Exception("部分索引移除了旧来源的历史。");
        fixture.Partial=false;
        await Sync(nextSource);
        var staging=Path.Combine(root,"imported-staging");
        if (File.Exists(Record(fixture.Mirror)) || !File.Exists(Path.Combine(staging,fixture.Mirror+".jsonl")) ||
            !File.Exists(Path.Combine(staging,"safecode-inactive-"+fixture.Mirror+".json")) ||
            !File.Exists(Record(fixture.NextMirror)) || !File.ReadAllBytes(original).SequenceEqual(native))
            throw new Exception("切换历史来源后未正确隐藏镜像，或原生记录发生了变化。");
        fixture.Enabled=false;
        await Sync(nextSource);
        if (File.Exists(Record(fixture.NextMirror)) || !Directory.Exists(actual))
            throw new Exception("关闭历史同步后未隐藏镜像，或真实目录被清理。");
        Console.WriteLine("SCOPED_HISTORY_DEDUP_DELETE_AND_SOURCE_SWITCH_OK");
    }

    private sealed class ScopedMirrorFixture(string actual) : HttpMessageHandler
    {
        internal string NativeCli {get;}=Guid.NewGuid().ToString("D");
        internal string Duplicate {get;}=Guid.NewGuid().ToString("D");
        internal string Deleted {get;}=Guid.NewGuid().ToString("D");
        internal string Mirror {get;}=Guid.NewGuid().ToString("D");
        internal string NextMirror {get;}=Guid.NewGuid().ToString("D");
        private readonly string project=Guid.NewGuid().ToString("D");
        internal bool Next, Partial, Enabled=true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath;
            object Row(string scope,string[] localScopes) =>
                new {id=scope,scope,localScopes,title="Fixture",updated=1700000000000,count=1};
            object body=path=="/v1/desktop-history"
                ? new {developer=Enabled,partial=Partial,projects=new[] {new {id=project,name="Fixture",
                    directory=actual,sessions=Next ? [Row(NextMirror,[])] :
                        new[] {Row(Duplicate,[NativeCli]),Row(Deleted,[]),Row(Mirror,[])}}}}
                : new {scope=path.Split('/')[^1],messages=new[]{new {role="assistant",kind="text",content="Stored fixture"}}};
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {Content=new StringContent(JsonSerializer.Serialize(body))});
        }
    }

    private static async Task CheckKeyHistoryAsync()
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(5));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listener=>listener.UseHttps(certificate)));
        await using var gateway=builder.Build();
        string model="claude-fixture";
        bool rejectCatalog=false;
        object[]? storeCatalog=null;
        gateway.MapGet("/v1/cloudcli/models",(HttpRequest request)=>
            rejectCatalog||request.Query["catalog"]!="web"
                ? Results.StatusCode(503)
                : Results.Json(new {data=storeCatalog ?? [new {id=model}]}));
        gateway.MapGet("/v1/models",()=>new {data=new[]{new {id="claude-fixture"}}});
        gateway.MapPost("/v1/cloudcli/messages", async (HttpRequest request) =>
        {
            if (storeCatalog == null) return Results.StatusCode(503);
            using var body=await JsonDocument.ParseAsync(request.Body);
            return Results.Text(body.RootElement.GetProperty("model").GetString()!);
        });
        var modeRequests=new System.Collections.Concurrent.ConcurrentQueue<string>();
        gateway.MapPost("/v1/cloudcli/messages/{mode}", (string mode) =>
        {
            modeRequests.Enqueue(mode);
            return mode=="dontAsk" ? Results.NotFound(new {error=new {message="Unknown endpoint"}}) : Results.Ok();
        });
        bool confirmRevoke=false;
        int? deviceCapabilityError=null;
        int revokeAttempts=0;
        gateway.MapPost("/v1/device-control",async (HttpRequest request) =>
        {
            using var body=await JsonDocument.ParseAsync(request.Body);
            var action=body.RootElement.GetProperty("action").GetString();
            if (action=="capability")
                return deviceCapabilityError is int status ? Results.StatusCode(status) : Results.Json(new {httpsTunnel=true});
            if (action!="revoke") return Results.NotFound();
            if (body.RootElement.GetProperty("deviceProof").GetString()!="fixture-binding-proof") return Results.Forbid();
            revokeAttempts++;
            return Results.Json(new {revoked=confirmRevoke});
        });
        await gateway.StartAsync();
        string directory=Directory.CreateTempSubdirectory("safecode-key-history-").FullName;
        try
        {
            string library=Path.Combine(directory,"configLibrary");
            var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var pin=Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
            var first=new PublicGatewayTicket(gateway.Urls.Single(),pin,new string('a',43));
            var second=first with {Key=new string('b',43)};
            using(var wrongPin=new HttpClient(DesktopKeyAccess.RemoteHandler(first with {Pin=new string('0',64)}))
                {BaseAddress=new Uri(first.Url)})
            {
                try
                {
                    using var failed=await DesktopKeyAccess.VerifyRemoteAsync(wrongPin,CancellationToken.None);
                    throw new Exception("模型验证接受了错误的网关证书指纹。");
                }
                catch(HttpRequestException error) when(error.HttpRequestError==HttpRequestError.SecureConnectionError &&
                    error.Message.Contains("TLS",StringComparison.Ordinal)) { }
            }
            using(var reserved=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp))
            {
                reserved.Bind(new IPEndPoint(IPAddress.Loopback,0));
                var refused=first with {Url=$"https://127.0.0.1:{((IPEndPoint)reserved.LocalEndPoint!).Port}"};
                using var client=new HttpClient(DesktopKeyAccess.RemoteHandler(refused)){BaseAddress=new Uri(refused.Url)};
                try
                {
                    using var failed=await DesktopKeyAccess.VerifyRemoteAsync(client,CancellationToken.None);
                    throw new Exception("模型验证接受了未监听的网关端口。");
                }
                catch(HttpRequestException error) when(error.HttpRequestError==HttpRequestError.ConnectionError &&
                    error.Message.Contains("TCP 端口",StringComparison.Ordinal) &&
                    (error.Message.Contains("拒绝连接",StringComparison.Ordinal)||error.Message.Contains("超时",StringComparison.Ordinal))) { }
            }
            Console.WriteLine("MAC_GATEWAY_TCP_AND_TLS_ERRORS_DISTINCT_OK");
            string Encode(PublicGatewayTicket ticket)=>"sc1."+Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(ticket,json))
                .TrimEnd('=').Replace('+','-').Replace('/','_');
            string legacyProfile=Guid.NewGuid().ToString("D");
            using var portCheck=new TcpListener(IPAddress.Loopback,0);
            portCheck.Start();
            int originalPort=((IPEndPoint)portCheck.LocalEndpoint).Port;
            portCheck.Stop();
            DesktopKeyAccess.WriteProfileFile(Path.Combine(directory,"desktop-key.state"),
                LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(
                    new {Remote=first,Local="fixture-local",Port=originalPort,Profile=legacyProfile,Previous=""},json)));
            using var access=new DesktopKeyAccess(directory,LocalSecrets.Protect,LocalSecrets.Unprotect,library);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            string CurrentHistory()
            {
                string id=(string)DesktopKeyAccess.ReadProfileMeta(library)["appliedId"]!;
                var profile=JsonNode.Parse(File.ReadAllText(Path.Combine(library,id+".json")))!;
                if((bool?)profile["claudeAiImport"]?["automatic3pImport"]!=false)
                    throw new Exception("切换 Key 时允许了共享历史的自动导入。");
                return (string)profile["deploymentOrganizationUuid"]!;
            }
            await access.EnableAsync("",deadline.Token,useSaved:true);
            string activeBinding=Path.Combine(directory,"desktop-key.state");
            var originalBinding=File.ReadAllBytes(activeBinding);
            var replacement=await access.EnableAsync(Encode(second),deadline.Token,replace:true,checkDevice:true);
            if (replacement is not DesktopKeyAccess.DeviceSetup {Switching:true} setup || setup.Remote!=second)
                throw new Exception("手动更换 Key 没有进入按原绑定解绑的切换流程。");
            if (!access.Running || revokeAttempts!=0 || !File.ReadAllBytes(activeBinding).SequenceEqual(originalBinding))
                throw new Exception("候选 Key 验证期间改变了当前接入。");
            Console.WriteLine("DESKTOP_MANUAL_KEY_REPLACEMENT_VALIDATES_BEFORE_SWITCH_OK");
            if (DiagnosticTrace.OperationFor("desktopKey.authorizeDevice",default)!="desktop_key_enable")
                throw new Exception("手动设备授权未接入 Key 启用诊断。");
            async Task CheckEnableFailure(string code,string phase,string errorKind)
            {
                try
                {
                    await access.EnableAsync(code,deadline.Token,replace:true,checkDevice:true);
                }
                catch (Exception error) when (DiagnosticTrace.ErrorKind(error)==errorKind)
                {
                    var report=new DiagnosticTrace("desktop_key_enable",0).Finish(error);
                    if(report.Stage!=phase || report.ErrorKind!=errorKind ||
                       !access.Running || revokeAttempts!=0 || !File.ReadAllBytes(activeBinding).SequenceEqual(originalBinding))
                        throw new Exception("诊断标错阶段或失败时改变了当前接入。");
                    if(ConnectionErrors.DescribeOperation(error)==error.Message)
                        throw new Exception("原生错误提示没有显示失败步骤。");
                    return;
                }
                throw new Exception("启用步骤没有产生预期失败。");
            }
            await CheckEnableFailure(Encode(second with {Pin=new string('0',64)}),"key_model_catalog","crypto_error");
            deviceCapabilityError=403;
            await CheckEnableFailure(Encode(second),"key_device_capability","operation_failed");
            var unboundState=originalBinding;
            var boundState=JsonNode.Parse(LocalSecrets.Unprotect(unboundState))!.AsObject();
            boundState["device"]=JsonSerializer.SerializeToNode(new DesktopKeyAccess.DeviceBinding(
                "0123456789abcdef0123","fixture-device-proof","mac-0123456789abcdef0123",19000,"fixture-public-key"),json);
            originalBinding=LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(boundState,json));
            File.WriteAllBytes(activeBinding,originalBinding);
            try
            {
                deviceCapabilityError=404;
                await CheckEnableFailure(Encode(second),"key_device_capability","operation_failed");
            }
            finally
            {
                deviceCapabilityError=null;
                originalBinding=unboundState;
                File.WriteAllBytes(activeBinding,unboundState);
            }
            Console.WriteLine("DESKTOP_KEY_SWITCH_PRESERVES_DEVICE_WHEN_NEW_GATEWAY_HAS_NO_PAIRING_OK");
            var corruptState=originalBinding.ToArray();
            corruptState[^1]^=1;
            File.WriteAllBytes(activeBinding,corruptState);
            try
            {
                await access.EnableAsync(Encode(second),deadline.Token,replace:true,checkDevice:true);
                throw new Exception("接入设置不完整时仍尝试启用。");
            }
            catch(CryptographicException error)
            {
                var report=new DiagnosticTrace("desktop_key_enable",0).Finish(error);
                if(report.Stage!="key_local_state" || report.ErrorKind!="crypto_error" || !access.Running)
                    throw new Exception("本机解密失败与 TLS 阶段未区分。");
            }
            finally { File.WriteAllBytes(activeBinding,originalBinding); }
            Console.WriteLine("DESKTOP_KEY_ENABLE_CLASSIFIES_LOCAL_TLS_AND_DEVICE_FAILURES_OK");
            async Task WaitForConnectivity(bool expected)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                wait.CancelAfter(TimeSpan.FromSeconds(7));
                while (access.ConnectionStatus.GatewayConnected != expected)
                    await Task.Delay(50, wait.Token);
            }

            // No call to the Desktop relay is needed for the first green state.
            await WaitForConnectivity(true);
            if (await DesktopKeyAccess.CheckGatewayHandshakeAsync(new Uri(first.Url), new byte[32], deadline.Token))
                throw new Exception("网关证书指纹不匹配时仍报告连通。");
            var firstHistory=CurrentHistory();
            if(firstHistory!=legacyProfile)throw new Exception("已接入 Key 的历史标识没有保留。");
            var savedProfile=Path.Combine(library,legacyProfile+".json");
            var originalProfile=JsonNode.Parse(File.ReadAllText(savedProfile))!;
            var endpoint=new Uri((string)originalProfile["inferenceGatewayBaseUrl"]!);
            var bearer=(string)originalProfile["inferenceGatewayApiKey"]!;
            using (var client = new HttpClient { BaseAddress = endpoint })
            {
                client.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
                using var failure = await client.PostAsync("/v1/messages", new StringContent("{}"), deadline.Token);
                if ((int)failure.StatusCode != 503 || !access.ConnectionStatus.GatewayConnected)
                    throw new Exception("聊天失败影响了网关连通状态。");
            }
            File.WriteAllText(Path.Combine(directory,"config.json"),JsonSerializer.Serialize(new {lastKnownAccountUuid=Guid.NewGuid()}));
            var sessionRoot=Directory.CreateDirectory(DesktopWebHistory.SessionRoot(directory,firstHistory)!).FullName;
            var cliId=Guid.NewGuid();
            var sessionFile=Path.Combine(sessionRoot,"local_"+Guid.NewGuid()+".json");
            File.WriteAllText(Path.Combine(sessionRoot,"local_incomplete.json"),"{");
            using (var client=new HttpClient {BaseAddress=endpoint})
            {
                client.DefaultRequestHeaders.Authorization=new("Bearer",bearer);
                client.DefaultRequestHeaders.Add("x-claude-code-session-id",cliId.ToString("D"));
                // Exercise the actual local relay with identical visible rows before
                // and after the gateway withdraws the hidden route.
                const string normal="safecode-claude-desktop/example", ultra="safecode-claude-desktop-ultra/example";
                var basic=new { id="safecode-codex-gpt-example",desktop_model_id=normal,supported_effort_levels=new[]{"high","max"} };
                storeCatalog=[new {id="opus"},new {id="claude-opus-5-5"},basic,
                    new { id="safecode-codex-ultra/gpt-example",desktop_model_id=ultra }];
                async Task CheckDiscovery(bool native)
                {
                    const string path="/v1/models?limit=1000";
                    using var anonymous=new HttpClient {BaseAddress=endpoint};
                    using var rejected=await anonymous.GetAsync(path,deadline.Token);
                    if(rejected.StatusCode!=HttpStatusCode.Unauthorized)
                        throw new Exception("未验证接入凭据就返回了模型介绍。");
                    var profile=JsonNode.Parse(File.ReadAllBytes(savedProfile))!;
                    var discovery=JsonNode.Parse(await client.GetStringAsync(path,deadline.Token))!;
                    var rows=discovery["data"]!.AsArray();
                    if((bool?)profile["modelDiscoveryEnabled"]!=true||rows.Count!=(native?2:3)||
                       !rows.Select(m=>(string?)m!["id"]).SequenceEqual(profile["inferenceModels"]!.AsArray().Select(m=>(string?)m!["name"]))||
                       (string?)discovery["first_id"]!="claude-opus-5-5"||rows[0]!["description"]!=null||
                       (string?)discovery["last_id"]!=(native?normal:ultra)||(bool?)discovery["has_more"]!=false||
                       rows.Skip(1).Any(m=>(string?)m!["description"]!="SafecodeAPI"))
                        throw new Exception("桌面发现的模型、GPT 副标题或 Ultra 路由与当前 Key 不一致。");
                }
                async Task CheckModel(bool enabled,string sent,string expected)
                {
                    DesktopKeyAccess.WriteProfileFile(sessionFile,JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        cliSessionId=cliId,permissionMode="auto",model=normal,sessionSettings=new {ultracode=enabled}
                    }));
                    using var result=await client.PostAsync("/v1/messages",new StringContent(
                        JsonSerializer.Serialize(new { model=sent,output_config=new {effort="medium"} })),deadline.Token);
                    if (!result.IsSuccessStatusCode || await result.Content.ReadAsStringAsync(deadline.Token)!=expected)
                        throw new Exception("GPT 开关与当前客户端、会话模型或网关授权不一致。");
                }
                if (OperatingSystem.IsMacOS() && !access.UseNativeUltracode)
                    throw new Exception("Mac 未默认使用原生 Ultracode 开关。");
                if (access.UseNativeUltracode)
                {
                    await access.PrepareLaunchAsync(deadline.Token);
                    await CheckModel(true,normal,ultra);
                }
                access.UseNativeUltracode=false;
                await access.PrepareLaunchAsync(deadline.Token);
                await CheckDiscovery(false);
                await CheckModel(true,normal,normal);
                access.UseNativeUltracode=true;
                await access.PrepareLaunchAsync(deadline.Token);
                await CheckDiscovery(true);
                await CheckModel(true,normal,ultra);
                await CheckModel(false,normal,normal);
                await CheckModel(true,"safecode-ultracode/opus","safecode-ultracode/opus");
                storeCatalog=[new {id="claude-opus-5-5"},basic];
                await access.RefreshModelsAsync(deadline.Token);
                await CheckDiscovery(true);
                await CheckModel(true,normal,normal);
                storeCatalog=null;
                access.UseNativeUltracode=OperatingSystem.IsMacOS();
                await access.PrepareLaunchAsync(deadline.Token);
                if((bool?)JsonNode.Parse(File.ReadAllBytes(savedProfile))!["modelDiscoveryEnabled"]!=false)
                    throw new Exception("撤回 GPT 后仍然启用了模型介绍。");
                Console.WriteLine("DESKTOP_GPT_SUBTITLE_AUTH_AND_REFRESH_OK");
                Console.WriteLine("NATIVE_ULTRACODE_SESSION_AND_CATALOG_REFRESH_OK");
                async Task CheckStatus(int expected)
                {
                    using var result=await client.PostAsync("/v1/messages",new StringContent("{}"),deadline.Token);
                    if((int)result.StatusCode!=expected)
                        throw new Exception($"桌面权限模式转发返回 {(int)result.StatusCode}，预期 {expected}。");
                }
                foreach (var mode in new[]{"default","plan","acceptEdits","dontAsk","bypassPermissions","auto","unsupported"})
                {
                    DesktopKeyAccess.WriteProfileFile(sessionFile,JsonSerializer.SerializeToUtf8Bytes(new {cliSessionId=cliId,permissionMode=mode}));
                    await CheckStatus(mode switch {"dontAsk"=>409,"auto"=>503,"unsupported"=>400,_=>200});
                }
                File.Delete(sessionFile);
                var firstRequest=CheckStatus(200);
                await Task.Delay(450,deadline.Token);
                DesktopKeyAccess.WriteProfileFile(sessionFile,JsonSerializer.SerializeToUtf8Bytes(new {cliSessionId=cliId,permissionMode="plan"}));
                await firstRequest;
                if(modeRequests.Last()!="plan")throw new Exception("新会话模式尚未保存时，首条消息提前发到了网关。");

                File.WriteAllText(sessionFile,"{");
                var duringWrite=CheckStatus(200);
                await Task.Delay(450,deadline.Token);
                DesktopKeyAccess.WriteProfileFile(sessionFile,JsonSerializer.SerializeToUtf8Bytes(new {cliSessionId=cliId,permissionMode="manual"}));
                await duringWrite;
                File.WriteAllText(sessionFile,"{");
                await CheckStatus(409);
                File.Delete(sessionFile);
                await CheckStatus(200);
            }
            if(!modeRequests.SequenceEqual(new[]{"default","plan","acceptEdits","dontAsk","bypassPermissions","plan","default","native"}))
                throw new Exception("同一会话切换权限时发送到了错误的网关入口。");
            Console.WriteLine("MAC_SESSION_MODE_SWITCH_AND_OLD_GATEWAY_OK");
            Console.WriteLine("DESKTOP_SESSION_MODE_WAITED_FOR_NEW_AND_INCOMPLETE_RECORDS_OK");
            Console.WriteLine("MAC_GATEWAY_PINNED_TLS_WITHOUT_CHAT_OK");
            await DesktopKeyAccess.CheckLaunchRouteAsync(endpoint.Port,bearer,deadline.Token);
            await access.StopAsync();

            // Simulate a SafeCode restart while Desktop keeps its original URL and bearer.
            using(var recovered=new DesktopKeyAccess(directory,LocalSecrets.Protect,LocalSecrets.Unprotect,library))
            {
                using(var blocker=new TcpListener(IPAddress.Loopback,endpoint.Port))
                {
                    blocker.Start();
                    try
                    {
                        await recovered.EnableAsync("",deadline.Token,useSaved:true);
                        throw new Exception("已保存的本机端口被占用时更改了接入地址。");
                    }
                    catch(InvalidOperationException error)when(error.Message.Contains("已被占用"))
                    {
                        if(!JsonNode.DeepEquals(originalProfile,JsonNode.Parse(File.ReadAllText(savedProfile))))
                            throw new Exception("接入失败时覆盖了桌面原有配置。");
                    }
                }
                await recovered.EnableAsync("",deadline.Token,useSaved:true);
                var models=await DesktopKeyAccess.CheckLaunchRouteAsync(endpoint.Port,bearer,deadline.Token);
                if(models.Count!=1||CurrentHistory()!=firstHistory)
                    throw new Exception("恢复同一把 Key 后，原桌面地址或历史失效。");

                model="claude-new-fixture";
                await recovered.PrepareLaunchAsync(deadline.Token);
                var current=JsonNode.Parse(File.ReadAllText(savedProfile))!;
                if(!current["inferenceModels"]!.AsArray().Select(row=>(string?)row?["name"]).SequenceEqual(new[]{model})||
                   (string?)current["inferenceGatewayApiKey"]!=bearer||CurrentHistory()!=firstHistory)
                    throw new Exception("启动时未替换模型列表，或覆盖了已有 Key 与历史。");

                rejectCatalog=true;
                try
                {
                    await recovered.PrepareLaunchAsync(deadline.Token);
                    throw new Exception("模型目录失败时仍通过启动检查。");
                }
                catch(InvalidOperationException error) when(error.Message.Contains("HTTP 503"))
                {
                    if(!JsonNode.DeepEquals(current,JsonNode.Parse(File.ReadAllText(savedProfile))))
                        throw new Exception("模型目录失败时覆盖了已有配置。");
                }
                rejectCatalog=false;
                model="claude-fixture";
            }
            Console.WriteLine("MAC_DESKTOP_RELAY_RESTART_PRESERVES_ENDPOINT_OK");
            var account=Guid.NewGuid().ToString("D");
            var oldOrganization=Guid.NewGuid().ToString("D");
            var sessionName=$"local_{Guid.NewGuid():D}.json";
            var history=Path.Combine(directory,"claude-code-sessions",account);
            var oldRecord=Path.Combine(history,oldOrganization,sessionName);
            var sharedRecord=Path.Combine(history,firstHistory,sessionName);
            DesktopKeyAccess.WriteProfileFile(Path.Combine(directory,"config.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { lastKnownAccountUuid=account }));
            var oldTranscript=Path.Combine(history,oldOrganization,"imported-staging","fixture.jsonl");
            DesktopKeyAccess.WriteProfileFile(oldTranscript,"fixture transcript"u8.ToArray());
            var original=JsonSerializer.SerializeToUtf8Bytes(new { stagedTranscriptPath=oldTranscript });
            DesktopKeyAccess.WriteProfileFile(oldRecord,original);
            DesktopWebHistory.MergeLocalHistory(directory,firstHistory,[oldOrganization]);
            var sharedTranscript=(string?)JsonNode.Parse(File.ReadAllText(sharedRecord))?["stagedTranscriptPath"];
            if (sharedTranscript==null || sharedTranscript==oldTranscript ||
                File.ReadAllText(sharedTranscript)!="fixture transcript" || !File.ReadAllBytes(oldRecord).SequenceEqual(original))
                throw new Exception("迁移桌面历史后，原档或已暂存记录丢失。");
            string keyList = Path.Combine(directory,"desktop-key-list.state");
            var validList = File.ReadAllBytes(keyList);
            var damagedList = validList.ToArray();
            damagedList[^1] ^= 1;
            File.WriteAllBytes(keyList,damagedList);
            string statePath=Path.Combine(directory,"desktop-key.state");
            var state=JsonNode.Parse(LocalSecrets.Unprotect(File.ReadAllBytes(statePath)))!.AsObject();
            state["device"]=JsonSerializer.SerializeToNode(new DesktopKeyAccess.DeviceBinding(
                "fixture-device","fixture-binding-proof","fixture-alias",12345,"fixture-public"),json);
            File.WriteAllBytes(statePath,LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(state)));
            // Older installs may not yet have the separate history namespace marker.
            File.Delete(Path.Combine(directory,"desktop-history-organization"));
            try
            {
                await access.DisableAsync(deadline.Token);
                if (!access.Configured || revokeAttempts!=1 || !File.ReadAllBytes(keyList).SequenceEqual(damagedList))
                    throw new Exception("网关没有确认解绑时丢失了本机绑定。");
                var malformedList=LocalSecrets.Protect("{"u8.ToArray());
                File.WriteAllBytes(keyList,malformedList);
                var pending=JsonNode.Parse(LocalSecrets.Unprotect(File.ReadAllBytes(statePath)))!.AsObject();
                var remote=pending["remote"]!.AsObject();
                var originalPin=remote["pin"]!.GetValue<string>();
                remote["pin"]=new string('0',64);
                File.WriteAllBytes(statePath,LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(pending)));
                var failed=JsonSerializer.SerializeToElement(await access.DisableAsync(deadline.Token),json);
                if(!failed.GetProperty("unbindPending").GetBoolean() || !failed.GetProperty("error").GetString()!.Contains("TLS") ||
                   revokeAttempts!=1 || !File.ReadAllBytes(keyList).SequenceEqual(malformedList))
                    throw new Exception("证书不匹配时未准确保留并说明待解绑状态。");
                remote["pin"]=originalPin;
                File.WriteAllBytes(statePath,LocalSecrets.Protect(JsonSerializer.SerializeToUtf8Bytes(pending)));
                confirmRevoke=true;
                await access.DisableAsync(deadline.Token);
                if (revokeAttempts!=2 || access.Configured || !File.ReadAllBytes(keyList).SequenceEqual(malformedList))
                    throw new Exception("损坏的旧 Key 列表阻塞了解绑，或其密文遭到了改写。");
            }
            finally { File.WriteAllBytes(keyList,validList); }
            Console.WriteLine("DAMAGED_KEY_LIST_UNLINK_OK");
            await access.EnableAsync(Encode(second),deadline.Token);
            var secondHistory=CurrentHistory();
            if(secondHistory!=firstHistory || !File.Exists(sharedRecord))
                throw new Exception("切换 Key 后没有保留设备上的会话标识和历史。");
            await access.DisableAsync(deadline.Token);
            await access.EnableAsync(Encode(first),deadline.Token);
            if(CurrentHistory()!=firstHistory)throw new Exception("切回原 Key 没有加载原来的历史标识。");
            await WaitForConnectivity(true);
            await gateway.StopAsync();
            await WaitForConnectivity(false);
            Console.WriteLine("MAC_GATEWAY_DISCONNECT_DETECTED_OK");
            Console.WriteLine("MAC_DESKTOP_KEY_HISTORY_SHARED_AND_MIGRATED_OK");
        }
        finally { await gateway.StopAsync(); Directory.Delete(directory,true); }
    }
}
