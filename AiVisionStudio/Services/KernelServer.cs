using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiVisionStudio.Models;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

/// <summary>自研内核：按原版 22 个接口的协议，用本机算子实现对外服务（--serve 端口）。</summary>
public static class KernelServer
{
    static readonly JsonSerializerOptions Opt = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static HttpListener _listener;
    static readonly object Gate = new();
    static ProjectState _project = ProjectState.Empty();
    static readonly ExecutionEngine Engine = new();
    static readonly Dictionary<int, byte[]> _renders = new();
    static KOp _clipboard;
    static volatile bool _running;
    static DateTime _lastRun = DateTime.Now;
    static double _lastMs;

    public static void Run(int port)
    {
        DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
        Console.WriteLine($"自研内核：驱动 {DriverCatalog.Count} 个");
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
#if STUDIO_OFFLINE_LICENSE
        if (App.LicenseExpired) { Stop(); return; }
#endif
        Console.WriteLine($"自研内核已监听 http://127.0.0.1:{port}/");
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch (Exception) { break; }
#if STUDIO_OFFLINE_LICENSE
            if (App.LicenseExpired) { ctx.Response.Abort(); break; }
#endif
            _ = Task.Run(() => Handle(ctx));
        }
    }

    public static void Stop() => _listener?.Stop();

    // ---------- 路由 ----------

    static void Handle(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            if (path.StartsWith("/api/dev/websocket/")) { ServeWs(ctx, path); return; }
            if (path == "/api/dev/render/image" && ctx.Request.HttpMethod == "GET") { ServeImage(ctx); return; }
            var body = ReadBody(ctx);
            JsonObject res;
            switch (path)
            {
                case "/api/dev/operation/manage": res = OperationManage(body); break;
                case "/api/dev/project/manage": res = ProjectManage(body); break;
                case "/api/dev/project/program": res = ProgramCommand(body); break;
                case "/api/dev/project/operation": res = OperationCommand(body); break;
                case "/api/dev/project/control": res = Control(body); break;
                case "/api/dev/project/variables/global": res = Ok(new JsonObject { ["variables"] = new JsonArray() }); break;
                case "/api/dev/project/variables/outputs": res = Ok(new JsonObject { ["variables"] = new JsonArray() }); break;
                case "/api/dev/project/recipe": res = Ok(new JsonObject { ["recipes"] = new JsonArray() }); break;
                case "/api/dev/render/renderer": res = Renderer(body); break;
                case "/api/dev/settings/set": res = Ok(null); break;
                case "/api/dev/device/manage":
                case "/api/dev/project/device": res = Ok(new JsonObject { ["devices"] = new JsonArray() }); break;
                default: res = Ok(new JsonObject()); break;
            }
            WriteJson(ctx, res);
        }
        catch (Exception e)
        {
            try { WriteJson(ctx, Err(-1, e.Message)); } catch { }
        }
    }

    static JsonObject Ok(JsonNode data)
    {
        var o = new JsonObject { ["code"] = 0, ["message"] = "success" };
        if (data != null) o["data"] = data;
        return o;
    }

    static JsonObject Err(int code, string message) => new() { ["code"] = code, ["message"] = message };

    static JsonObject Body(JsonObject b) => b ?? new JsonObject();
    static string Str(JsonObject b, string key) => b?[key]?.GetValue<string>() ?? "";

    // ---------- 算子目录 ----------

    static JsonObject OperationManage(JsonObject body)
    {
        var groups = new List<(string Top, string Sub, DriverDef Def)>();
        foreach (var def in DriverCatalog.All)
        {
            var g = def.Group ?? "";
            var parts = g.Split('|');
            var top = parts.Length > 1 ? parts[0] : (g.Length > 0 ? g : "其他");
            var sub = parts.Length > 1 ? parts[1] : "常用";
            groups.Add((top, sub, def));
        }
        var topOrder = new[] { "2D", "2D Advanced", "3D", "Capture", "Sensor", "Communication", "File", "Logic", "Script", "Variable" };
        var root = new JsonArray();
        foreach (var top in groups.Select(g => g.Top).Distinct()
                     .OrderBy(t => { var i = Array.IndexOf(topOrder, t); return i < 0 ? 99 : i; }).ThenBy(t => t))
        {
            var subs = new JsonArray();
            foreach (var sub in groups.Where(g => g.Top == top).Select(g => g.Sub).Distinct().OrderBy(s => s))
            {
                var leaves = new JsonArray();
                foreach (var def in groups.Where(g => g.Top == top && g.Sub == sub).Select(g => g.Def).OrderBy(d => d.Driver))
                    leaves.Add(new JsonObject
                    {
                        ["label"] = DriverCatalog.Translate(def.Driver),
                        ["value"] = def.Driver,
                        ["authorized"] = true,
                        ["wait_for_create"] = false,
                    });
                subs.Add(new JsonObject
                {
                    ["label"] = (top.StartsWith("2D") || top.StartsWith("3D") ? top + " " : "") + DriverCatalog.Translate(sub),
                    ["value"] = top + "|" + sub,
                    ["children"] = leaves,
                });
            }
            root.Add(new JsonObject { ["label"] = top, ["value"] = top, ["children"] = subs });
        }
        return Ok(new JsonObject { ["operations"] = root });
    }

    // ---------- 工程 ----------

    static JsonObject ProjectManage(JsonObject b)
    {
        var cmd = Str(b, "command");
        switch (cmd)
        {
            case "new":
            {
                var name = Str(b, "name") is { Length: > 0 } n ? n : "new project";
                lock (Gate)
                {
                    _project = ProjectState.Create(name);
                    var dir = Path.Combine(AppContext.BaseDirectory, "UserData", "selfkernel");
                    Directory.CreateDirectory(dir);
                    _project.Path = Path.Combine(dir, name + ".aivs");
                }
                return Ok(ProjectInfo());
            }
            case "load":
            {
                var path = Str(b, "path");
                lock (Gate)
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        try { _project = ProjectState.FromFile(path); }
                        catch (Exception e) { Console.WriteLine("载入工程失败，按空工程处理：" + e.Message); _project = ProjectState.Open(path); }
                    }
                    else _project = ProjectState.Open(path);
                }
                return Ok(ProjectInfo());
            }
            case "save":
                lock (Gate) _project.Save();
                return Ok(ProjectInfo());
            case "close":
                lock (Gate) _project = ProjectState.Empty();
                return Ok(null);
            case "get_layout":
                return Ok(new JsonObject { ["layout"] = _project.Layout ?? DefaultLayout() });
            case "set_layout":
                if (b?["layout"] is JsonArray arr) _project.Layout = (JsonArray)arr.DeepClone();
                return Ok(null);
            default:
                return Ok(ProjectInfo());
        }
    }

    static JsonArray DefaultLayout()
    {
        return new JsonArray
        {
            new JsonObject
            {
                ["name"] = "IM0", ["type"] = "image", ["window"] = "image",
                ["panel"] = new JsonArray
                {
                    new JsonObject { ["row"] = "0", ["col"] = "0", ["rowSpan"] = "1", ["colSpan"] = "1" }
                }
            }
        };
    }

    static JsonObject ProjectInfo()
    {
        var programs = new JsonArray();
        foreach (var p in _project.Programs) programs.Add(new JsonObject { ["name"] = p.Name });
        return new JsonObject
        {
            ["path"] = _project.Path ?? "",
            ["default"] = _project.DefaultProgram ?? "main",
            ["active"] = _project.ActiveProgram ?? "main",
            ["create_time"] = _project.CreateTime,
            ["modify_time"] = _project.ModifyTime,
            ["create_version"] = "4.5.1",
            ["modify_version"] = "AI-Vision-Studio 4.5.1 (自研内核)",
            ["programs"] = programs,
        };
    }

    // ---------- 程序 ----------

    static JsonObject ProgramCommand(JsonObject b)
    {
        var cmd = Str(b, "command");
        switch (cmd)
        {
            case "activate":
                _project.ActiveProgram = Str(b, "name");
                return Ok(null);
            case "load":
            case "get":
            {
                var name = Str(b, "name");
                var prog = _project.Find(name);
                if (prog == null) return Err(-22, "program not found");
                var ops = new JsonArray();
                foreach (var op in prog.Ops)
                    ops.Add(new JsonObject
                    {
                        ["uuid"] = op.Uuid, ["driver"] = op.Driver, ["name"] = op.Name,
                        ["comment"] = op.Comment, ["enable"] = op.Enable, ["breakpoint"] = op.Breakpoint,
                        ["upgraded"] = false, ["window"] = op.Window,
                    });
                return Ok(new JsonObject { ["name"] = prog.Name, ["operations"] = ops });
            }
            case "add":
            {
                var name = Str(b, "name");
                _project.Find(name)?.Ops.Add(KOp.Create("main", "LoadImage"));
                return Ok(null);
            }
            case "delete":
            {
                var name = Str(b, "name");
                if (_project.Find(name) is { } p) p.Ops.Clear();
                return Ok(null);
            }
            default:
                return Ok(null);
        }
    }

    // ---------- 算子 ----------

    static JsonObject OperationCommand(JsonObject b)
    {
        var cmd = Str(b, "command");
        var programName = Str(b, "program_name");
        var prog = _project.Find(programName) ?? _project.Find(_project.ActiveProgram) ?? _project.Programs.FirstOrDefault();
        if (prog == null) return Err(-22, "program not found");
        switch (cmd)
        {
            case "add":
            case "insert":
            {
                var driver = Str(b, "driver");
                if (DriverCatalog.Get(driver) == null) return Err(-22, "driver not found: " + driver);
                var op = KOp.Create(prog.Name, driver);
                if (Str(b, "label") is { Length: > 0 } label) op.Name = label;
                var index = b?["index"]?.GetValue<int>() ?? prog.Ops.Count;
                index = Math.Clamp(index, 0, prog.Ops.Count);
                prog.Ops.Insert(index, op);
                _project.ModifyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return Ok(new JsonObject { ["uuid"] = op.Uuid });
            }
            case "load":
            {
                var uuid = Str(b, "operation_uuid");
                var op = prog.Ops.FirstOrDefault(x => x.Uuid == uuid);
                if (op == null) return Err(-22, "load operation failed");
                var def = DriverCatalog.Get(op.Driver);
                return Ok(new JsonObject
                {
                    ["uuid"] = op.Uuid,
                    ["name"] = op.Name,
                    ["driver"] = op.Driver,
                    ["window"] = op.Window,
                    ["parameters"] = new JsonObject
                    {
                        ["value"] = op.Value?.DeepClone() ?? Defaults(def),
                        ["bind"] = op.Bind?.DeepClone() ?? new JsonObject(),
                        ["define"] = Define(def),
                    },
                });
            }
            case "patch":
            {
                var uuid = Str(b, "operation_uuid");
                var op = prog.Ops.FirstOrDefault(x => x.Uuid == uuid);
                if (op == null) return Err(-22, "operation not found");
                var type = Str(b, "type");
                switch (type)
                {
                    case "parameters":
                        if (b?["value"] is JsonObject v) op.Value = (JsonObject)v.DeepClone();
                        if (b?["bind"] is JsonObject bd) op.Bind = (JsonObject)bd.DeepClone();
                        break;
                    case "name": op.Name = Str(b, "value"); break;
                    case "comment": op.Comment = Str(b, "value"); break;
                    case "enable":
                        op.Enable = b?["value"]?.GetValue<bool>() ?? op.Enable; break;
                    case "breakpoint":
                        op.Breakpoint = b?["value"]?.GetValue<bool>() ?? op.Breakpoint; break;
                }
                return Ok(null);
            }
            case "enabled":
            {
                var uuid = Str(b, "operation_uuid");
                if (prog.Ops.FirstOrDefault(x => x.Uuid == uuid) is { } op) op.Enable = b?["value"]?.GetValue<bool>() ?? op.Enable;
                return Ok(null);
            }
            case "delete":
            {
                var uuids = (b?["operation_uuid"] as JsonArray)?.Select(x => x?.GetValue<string>()).Where(x => x != null).ToHashSet()
                            ?? new HashSet<string>();
                prog.Ops.RemoveAll(x => uuids.Contains(x.Uuid));
                return Ok(null);
            }
            case "copy":
            {
                var uuid = Str(b, "operation_uuid");
                _clipboard = prog.Ops.FirstOrDefault(x => x.Uuid == uuid)?.Clone();
                return Ok(null);
            }
            case "paste":
            {
                if (_clipboard == null) return Ok(null);
                var copy = _clipboard.Clone();
                copy.Uuid = Guid.NewGuid().ToString();
                var index = b?["dest_index"]?.GetValue<int>() ?? prog.Ops.Count;
                prog.Ops.Insert(Math.Clamp(index, 0, prog.Ops.Count), copy);
                return Ok(null);
            }
            case "clipboard_state": return Ok(new JsonObject { ["copy"] = _clipboard != null, ["cut"] = false });
            case "order":
            {
                if (b?["order"] is JsonArray order)
                {
                    var map = order.Select(x => x?.GetValue<string>()).Where(x => x != null).ToList();
                    var sorted = map.Select(u => prog.Ops.FirstOrDefault(o => o.Uuid == u)).Where(o => o != null).ToList();
                    sorted.AddRange(prog.Ops.Where(o => !map.Contains(o.Uuid)));
                    prog.Ops.Clear(); prog.Ops.AddRange(sorted);
                }
                return Ok(null);
            }
            default: return Ok(null);
        }
    }

    static JsonObject Defaults(DriverDef def)
    {
        if (def?.ParameterValues is JsonElement el && el.ValueKind == JsonValueKind.Object)
            return (JsonObject)JsonNode.Parse(el.GetRawText());
        var o = new JsonObject();
        if (def != null) FillDefaults(def.Params, o);
        return o;
    }

    static void FillDefaults(IEnumerable<ParamSpec> specs, JsonObject target)
    {
        foreach (var s in specs)
        {
            if (s.Type == "group" || s.Children.Count > 0)
            {
                var child = new JsonObject();
                FillDefaults(s.Children, child);
                target[s.Name] = child;
                continue;
            }
            target[s.Name] = s.Default is JsonElement d
                ? JsonNode.Parse(d.GetRawText())
                : (s.Items.Count > 0 ? s.Items[0] : (s.Type is "float" or "int" ? 0 : ""));
        }
    }

    static JsonObject Define(DriverDef def)
    {
        var result = new JsonObject
        {
            ["input"] = Sections(def, "input"),
            ["basic"] = Sections(def, "basic"),
            ["advance"] = Sections(def, "advance"),
            ["list"] = Sections(def, "list"),
            ["render"] = Sections(def, "render"),
        };
        return result;
    }

    static JsonArray Sections(DriverDef def, string field)
    {
        var arr = new JsonArray();
        if (def == null) return arr;
        var col = def.Params.Where(p => (p.Field ?? "basic") == field || (field == "basic" && p.Field == "input")).ToList();
        foreach (var p in col) arr.Add(SpecNode(p));
        return arr;
    }

    static JsonObject SpecNode(ParamSpec p)
    {
        var node = new JsonObject
        {
            ["name"] = p.Name,
            ["seq"] = new JsonArray(p.Name),
            ["type"] = p.Type,
            ["depends"] = p.Depends is JsonElement dep ? JsonNode.Parse(dep.GetRawText()) : new JsonObject(),
            ["support_array"] = false,
            ["translate"] = true,
        };
        if (p.Items.Count > 0)
        {
            var items = new JsonArray();
            foreach (var i in p.Items) items.Add(i);
            node["items"] = items;
        }
        if (p.Minimum != null) node["min"] = p.Minimum.Value;
        if (p.Maximum != null) node["max"] = p.Maximum.Value;
        if (p.Default is JsonElement dv) node["default"] = JsonNode.Parse(dv.GetRawText());
        if (p.Children.Count > 0)
        {
            var kids = new JsonArray();
            foreach (var c in p.Children) kids.Add(SpecNode(c));
            node["children"] = kids;
        }
        return node;
    }

    // ---------- 运行 ----------

    static JsonObject Control(JsonObject b)
    {
        var cmd = Str(b, "command");
        switch (cmd)
        {
            case "clear":
                lock (Gate) _renders.Clear();
                return Ok(null);
            case "stop":
                Engine.Stop();
                return Ok(null);
            case "run":
            case "step":
            {
                var prog = _project.Find(Str(b, "program_name")) ?? _project.Find(_project.ActiveProgram) ?? _project.Programs.FirstOrDefault();
                if (prog == null) return Err(-22, "program not found");
                var ops = prog.Ops.Select(KOp.ToOperation).ToList();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var previousDir = Environment.CurrentDirectory;
                if (!string.IsNullOrWhiteSpace(_project.Path))
                    try { Environment.CurrentDirectory = Path.GetDirectoryName(_project.Path) ?? previousDir; } catch { }
                _running = true;
                try
                {
                    Engine.Run(ops, (msg, isErr) => Console.WriteLine((isErr ? "[NG] " : "[OK] ") + msg));
                }
                finally
                {
                    try { Environment.CurrentDirectory = previousDir; } catch { }
                    _running = false;
                    sw.Stop();
                    _lastMs = sw.Elapsed.TotalMilliseconds;
                    _lastRun = DateTime.Now;
                    CaptureRenders();
                }
                var states = new JsonArray();
                foreach (var op in ops)
                {
                    var outputs = new JsonObject();
                    if (Engine.Context.OpOutputs.TryGetValue(op.Uuid, out var vars) && vars?.All != null)
                        foreach (var kv in vars.All)
                            outputs[kv.Key] = kv.Value == null ? null : JsonValue.Create(kv.Value.ToString());
                    states.Add(new JsonObject
                    {
                        ["uuid"] = op.Uuid,
                        ["state"] = op.State.ToString(),
                        ["elapsed"] = op.ElapsedMs,
                        ["message"] = op.ErrorMessage ?? "",
                        ["outputs"] = outputs,
                    });
                }
                return Ok(new JsonObject { ["operations"] = states, ["elapsed"] = _lastMs });
            }
            case "test":
            {
                var driver = Str(b, "driver_name");
                var def = DriverCatalog.Get(driver);
                if (def == null) return Err(-22, "driver not found");
                var op = KOp.Create("test", driver);
                if (b?["parameters"] is JsonObject p) op.Value = (JsonObject)p.DeepClone();
                Engine.Run(new[] { KOp.ToOperation(op) }, (m, e) => Console.WriteLine((e ? "[NG] " : "[OK] ") + m));
                CaptureRenders();
                return Ok(null);
            }
            default: return Ok(null);
        }
    }

    static void CaptureRenders()
    {
        lock (Gate)
        {
            _renders.Clear();
            foreach (var kv in Engine.Context.Images.All)
            {
                if (kv.Value == null || kv.Value.Empty()) continue;
                try { Cv2.ImEncode(".png", kv.Value, out var buf); _renders[kv.Key] = buf; } catch { }
            }
        }
    }

    static JsonObject Renderer(JsonObject b)
    {
        return Ok(new JsonObject
        {
            ["image_type"] = "",
            ["image_uuid"] = Guid.NewGuid().ToString(),
            ["overlay"] = new JsonArray(),
        });
    }

    static void ServeImage(HttpListenerContext ctx)
    {
        var indexText = ctx.Request.QueryString["index"] ?? "0";
        int.TryParse(indexText, out var index);
        byte[] data = null;
        lock (Gate) _renders.TryGetValue(index, out data);
        if (data == null)
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
            return;
        }
        ctx.Response.ContentType = "image/png";
        ctx.Response.ContentLength64 = data.Length;
        ctx.Response.OutputStream.Write(data, 0, data.Length);
        ctx.Response.OutputStream.Flush();
        ctx.Response.Close();
    }

    // ---------- WebSocket ----------

    static void ServeWs(HttpListenerContext ctx, string path)
    {
        if (!ctx.Request.IsWebSocketRequest) { ctx.Response.StatusCode = 400; ctx.Response.Close(); return; }
        var wsTask = ctx.AcceptWebSocketAsync(null);
        wsTask.Wait();
        var ws = wsTask.Result.WebSocket;
        try
        {
            if (path.EndsWith("/startup"))
            {
                var names = new[]
                {
                    "AIDI3 Engine", "AdLink Dask", "Benano", "Do3Think", "FocalSpec", "HikRobot",
                    "Huayan", "Keyence", "LMI", "MVS", "Photoneo", "SmartRay", "Vzense", "Zivid",
                };
                var total = 55;
                for (var step = 1; step <= total; step++)
                {
                    var driver = names[(step - 1) % names.Length];
                    var payload = new JsonObject
                    {
                        ["driver"] = step <= names.Length ? driver : $"Component {step}",
                        ["require"] = "",
                        ["step"] = step,
                        ["total"] = total,
                        ["type"] = step <= names.Length ? "device" : "component",
                    };
                    var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString(Opt));
                    ws.SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).Wait();
                }
                Thread.Sleep(300);
            }
            else
            {
                // state / bus / broadcast / operator_notify：保持长连接，不推送
                Thread.Sleep(Timeout.Infinite);
            }
        }
        catch { }
        finally
        {
            try { ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(1000); } catch { }
        }
    }

    // ---------- 工具 ----------

    static JsonObject ReadBody(HttpListenerContext ctx)
    {
        if (!ctx.Request.HasEntityBody) return new JsonObject();
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    static void WriteJson(HttpListenerContext ctx, JsonObject obj)
    {
        var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString(Opt));
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.OutputStream.Flush();
        ctx.Response.Close();
    }

    // ---------- 状态模型 ----------

    sealed class KOp
    {
        public string Uuid { get; set; } = Guid.NewGuid().ToString();
        public string Driver { get; set; } = "";
        public string Name { get; set; } = "";
        public string Comment { get; set; } = "";
        public bool Enable { get; set; } = true;
        public bool Breakpoint { get; set; }
        public string Window { get; set; } = "image";
        public JsonObject Value { get; set; } = new();
        public JsonObject Bind { get; set; } = new();
        public OpState State { get; set; }
        public double ElapsedMs { get; set; }
        public string ErrorMessage { get; set; }

        public static KOp Create(string program, string driver)
        {
            var def = DriverCatalog.Get(driver);
            var values = def?.ParameterValues is JsonElement el && el.ValueKind == JsonValueKind.Object
                ? (JsonObject)JsonNode.Parse(el.GetRawText())
                : new JsonObject();
            return new KOp
            {
                Driver = driver,
                Name = DriverCatalog.Translate(driver),
                Window = def?.Window ?? "image",
                Value = values,
            };
        }

        public KOp Clone() => new()
        {
            Uuid = Uuid, Driver = Driver, Name = Name, Comment = Comment, Enable = Enable,
            Breakpoint = Breakpoint, Window = Window,
            Value = (JsonObject)Value.DeepClone(), Bind = (JsonObject)Bind.DeepClone(),
        };

        public static Operation ToOperation(KOp k)
        {
            var parameters = new YamlMappingNode();
            parameters.Add("value", ToYaml(k.Value));
            if (k.Bind.Count > 0) parameters.Add("bind", ToYaml(k.Bind));
            return new Operation
            {
                Uuid = k.Uuid,
                Driver = k.Driver,
                Name = k.Name,
                Comment = k.Comment,
                Enabled = k.Enable,
                Breakpoint = k.Breakpoint,
                ParametersRaw = parameters,
            };
        }

        static YamlNode ToYaml(JsonNode node)
        {
            switch (node)
            {
                case null: return new YamlScalarNode("");
                case JsonObject o:
                {
                    var map = new YamlMappingNode();
                    foreach (var kv in o) map.Add(kv.Key, ToYaml(kv.Value));
                    return map;
                }
                case JsonArray a:
                {
                    var seq = new YamlSequenceNode();
                    foreach (var item in a) seq.Add(ToYaml(item));
                    return seq;
                }
                case JsonValue v:
                {
                    if (v.TryGetValue<bool>(out var b)) return new YamlScalarNode(b ? "true" : "false");
                    if (v.TryGetValue<double>(out var d)) return new YamlScalarNode(d.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (v.TryGetValue<string>(out var s)) return new YamlScalarNode(s) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted };
                    return new YamlScalarNode(v.ToJsonString());
                }
                default: return new YamlScalarNode(node.ToJsonString());
            }
        }
    }

    sealed class KProgram
    {
        public string Name { get; set; } = "main";
        public List<KOp> Ops { get; } = new();
    }

    sealed class ProjectState
    {
        public string Name { get; set; } = "new project";
        public string Path { get; set; } = "";
        public string ActiveProgram { get; set; } = "main";
        public string DefaultProgram { get; set; } = "main";
        public long CreateTime { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public long ModifyTime { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public JsonArray Layout { get; set; }
        public List<KProgram> Programs { get; } = new();

        public static ProjectState Empty() => new();

        public static ProjectState Create(string name)
        {
            var p = new ProjectState { Name = string.IsNullOrWhiteSpace(name) ? "new project" : name };
            p.Programs.Add(new KProgram { Name = "main" });
            return p;
        }

        public static ProjectState Open(string path)
        {
            var p = new ProjectState { Path = path ?? "" };
            p.Programs.Add(new KProgram { Name = "main" });
            return p;
        }

        /// <summary>从原版 .aivs 读工程（YAML），转成内核内部模型。</summary>
        public static ProjectState FromFile(string path)
        {
            var programs = ProjectFile.Load(path);
            var p = new ProjectState { Path = path };
            foreach (var model in programs)
            {
                var kp = new KProgram { Name = string.IsNullOrWhiteSpace(model.Name) ? "main" : model.Name };
                foreach (var op in model.Operations)
                {
                    var (value, bind) = SplitParameters(op.ParametersRaw);
                    kp.Ops.Add(new KOp
                    {
                        Uuid = string.IsNullOrWhiteSpace(op.Uuid) ? Guid.NewGuid().ToString() : op.Uuid,
                        Driver = op.Driver ?? "",
                        Name = string.IsNullOrWhiteSpace(op.Name) ? op.Driver ?? "" : op.Name,
                        Comment = op.Comment ?? "",
                        Enable = op.Enabled,
                        Breakpoint = op.Breakpoint,
                        Value = value,
                        Bind = bind,
                    });
                }
                p.Programs.Add(kp);
                if (model.IsDefault) p.DefaultProgram = kp.Name;
            }
            if (p.Programs.Count == 0) p.Programs.Add(new KProgram { Name = "main" });
            p.ActiveProgram = p.DefaultProgram;
            return p;
        }

        static (JsonObject Value, JsonObject Bind) SplitParameters(object raw)
        {
            var value = new JsonObject();
            var bind = new JsonObject();
            if (raw is not YamlMappingNode map) return (value, bind);
            foreach (var kv in map.Children)
            {
                var key = kv.Key.ToString();
                if (key == "value" && kv.Value is YamlMappingNode v)
                    value = (JsonObject)YamlToJson(v);
                else if (key == "bind" && kv.Value is YamlMappingNode b)
                    bind = (JsonObject)YamlToJson(b);
            }
            return (value, bind);
        }

        static JsonNode YamlToJson(YamlNode node)
        {
            switch (node)
            {
                case YamlMappingNode map:
                {
                    var o = new JsonObject();
                    foreach (var kv in map.Children) o[kv.Key.ToString()] = YamlToJson(kv.Value);
                    return o;
                }
                case YamlSequenceNode seq:
                {
                    var a = new JsonArray();
                    foreach (var item in seq.Children) a.Add(YamlToJson(item));
                    return a;
                }
                case YamlScalarNode scalar:
                {
                    var text = scalar.Value ?? "";
                    if (bool.TryParse(text, out var b)) return JsonValue.Create(b);
                    if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
                        return JsonValue.Create(d);
                    return JsonValue.Create(text);
                }
                default:
                    return JsonValue.Create("");
            }
        }

        public KProgram Find(string name)
            => Programs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

        public void Save() => ModifyTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }
}
