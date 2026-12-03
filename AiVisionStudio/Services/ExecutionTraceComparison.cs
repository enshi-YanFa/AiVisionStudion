using System.IO;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AiVisionStudio.Services;

/// <summary>Compare captured state, without inferring equality when evidence is absent.</summary>
public static class ExecutionTraceComparison
{
    private sealed record Trace(JsonObject Manifest,Dictionary<string,JsonObject> Records);
    private static Trace Read(string directory)
    {
        var root=Path.GetFullPath(directory);var prefix=root.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        var manifest=JsonNode.Parse(File.ReadAllText(Path.Combine(root,"manifest.json"))).AsObject();
        if(manifest["schema"]?.GetValue<int>()!=1)throw new InvalidDataException("快照格式不支持；旧输出报告不能代替完整输入快照");
        var records=new Dictionary<string,JsonObject>(StringComparer.Ordinal);var verified=new HashSet<string>();
        string Resolve(string relative)
        {
            var path=Path.GetFullPath(Path.Combine(root,relative));
            if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("快照文件越出会话目录");
            return path;
        }
        void Verify(JsonNode node)
        {
            if(node is JsonObject map)
            {
                if(map["blob"] is JsonValue blob)
                {
                    string name=blob.GetValue<string>();if(verified.Add(name))
                    {
                        var bytes=File.ReadAllBytes(Resolve(name));
                        if(bytes.LongLength!=map["bytes"].GetValue<long>()||ExecutionTraceSession.Hash(bytes)!=map["sha256"].GetValue<string>())throw new InvalidDataException("快照数据缺失或被修改："+name);
                    }
                }
                foreach(var item in map)Verify(item.Value);
            }
            else if(node is JsonArray array)foreach(var item in array)Verify(item);
        }
        foreach(var entry in manifest["records"].AsArray())
        {
            string name=entry.GetValue<string>();var bytes=File.ReadAllBytes(Resolve(name));
            if(ExecutionTraceSession.Hash(bytes)!=manifest["record_sha256"]?[name]?.GetValue<string>())throw new InvalidDataException("快照步骤记录缺失或被修改："+name);
            var record=JsonNode.Parse(bytes).AsObject();Verify(record);
            if(!records.TryAdd(record["key"].GetValue<string>(),record))throw new InvalidDataException("快照调用标识重复");
        }
        return new(manifest,records);
    }
    public static JsonObject Compare(string baselineDirectory,string candidateDirectory,string outputDirectory,double absoluteTolerance=1e-6,double relativeTolerance=1e-6)
    {
        if(!double.IsFinite(absoluteTolerance)||!double.IsFinite(relativeTolerance)||absoluteTolerance<0||relativeTolerance<0)throw new ArgumentOutOfRangeException(nameof(absoluteTolerance));
        var baseline=Read(baselineDirectory);var candidate=Read(candidateDirectory);var records=new JsonArray();
        bool complete=baseline.Manifest["evidence_complete"]?.GetValue<bool>()==true&&candidate.Manifest["evidence_complete"]?.GetValue<bool>()==true
            &&baseline.Manifest["state"]?.GetValue<string>()=="completed"&&candidate.Manifest["state"]?.GetValue<string>()=="completed";
        bool Unavailable(JsonNode node)=>node is JsonObject m?(m["kind"]?.GetValue<string>()=="unavailable"||m.Any(p=>Unavailable(p.Value))):node is JsonArray a&&a.Any(Unavailable);
        List<object> Differences(JsonNode a,JsonNode b,bool output=false)
        {
            var changes=new List<object>();
            void Walk(JsonNode left,JsonNode right,string path,bool floatingValue=false)
            {
                if(changes.Count>=40)return;
                if(left is JsonObject x&&right is JsonObject y)
                {
                    if(x["blob"]!=null&&y["blob"]!=null&&!JsonNode.DeepEquals(x["sha256"],y["sha256"]))
                    {
                        var leftBytes=File.ReadAllBytes(Path.Combine(baselineDirectory,x["blob"].GetValue<string>()));
                        var rightBytes=File.ReadAllBytes(Path.Combine(candidateDirectory,y["blob"].GetValue<string>()));
                        var detail=new JsonObject{["path"]=path,["kind"]="binary_data",["baseline_bytes"]=leftBytes.Length,["candidate_bytes"]=rightBytes.Length};
                        int first=0;while(first<Math.Min(leftBytes.Length,rightBytes.Length)&&leftBytes[first]==rightBytes[first])first++;
                        detail["first_changed_byte"]=first;
                        if(x["encoding"]?.GetValue<string>()=="ordered XYZI float32 little-endian"&&y["encoding"]?.GetValue<string>()=="ordered XYZI float32 little-endian")
                        {
                            int count=Math.Min(leftBytes.Length,rightBytes.Length)/16,changed=0;double maxXYZ=0,maxIntensity=0;bool nonfinite=false;
                            for(int point=0;point<count;point++)
                            {
                                bool different=false;for(int axis=0;axis<4;axis++)
                                {
                                    int offset=point*16+axis*4;if(leftBytes.AsSpan(offset,4).SequenceEqual(rightBytes.AsSpan(offset,4)))continue;
                                    different=true;double delta=Math.Abs((double)BitConverter.ToSingle(leftBytes,offset)-BitConverter.ToSingle(rightBytes,offset));
                                    if(!double.IsFinite(delta)){nonfinite=true;continue;}if(axis==3)maxIntensity=Math.Max(maxIntensity,delta);else maxXYZ=Math.Max(maxXYZ,delta);
                                }
                                if(different)changed++;
                            }
                            detail["first_changed_point"]=first/16;detail["changed_overlapping_points"]=changed;detail["baseline_points"]=leftBytes.Length/16;detail["candidate_points"]=rightBytes.Length/16;
                            detail["max_xyz_absolute_difference"]=maxXYZ;detail["max_intensity_absolute_difference"]=maxIntensity;detail["nonfinite_difference"]=nonfinite;
                        }
                        changes.Add(detail);return;
                    }
                    bool statusFields=output&&path.EndsWith("/fields",StringComparison.Ordinal)&&(x.ContainsKey("Result")||x.ContainsKey("_driver"));
                    foreach(var key in x.Select(p=>p.Key).Union(y.Select(p=>p.Key)).OrderBy(k=>k,StringComparer.Ordinal))
                    {
                        if(statusFields&&key=="Time")continue;
                        if(!x.ContainsKey(key)||!y.ContainsKey(key)){changes.Add(new{path=path+"/"+key,kind="missing_field"});continue;}
                        Walk(x[key],y[key],path+"/"+key,key=="value"&&x["kind"]?.GetValue<string>()=="float"&&y["kind"]?.GetValue<string>()=="float");
                    }
                }
                else if(left is JsonArray la&&right is JsonArray ra)
                {
                    if(la.Count!=ra.Count)changes.Add(new{path,kind="array_length",baseline=la.Count,candidate=ra.Count});
                    for(int i=0;i<Math.Min(la.Count,ra.Count);i++)Walk(la[i],ra[i],path+"/"+i);
                }
                else if(left is JsonValue lv&&right is JsonValue rv&&lv.TryGetValue<double>(out var ld)&&rv.TryGetValue<double>(out var rd))
                {double tolerance=output&&floatingValue?absoluteTolerance+relativeTolerance*Math.Max(Math.Abs(ld),Math.Abs(rd)):0;if(Math.Abs(ld-rd)>tolerance)changes.Add(new{path,kind="numeric",baseline=ld,candidate=rd,absolute_error=Math.Abs(ld-rd)});}
                else if(!JsonNode.DeepEquals(left,right))changes.Add(new{path,kind="value_or_type",baseline=left?.DeepClone(),candidate=right?.DeepClone()});
            }
            Walk(a,b,"");return changes;
        }
        foreach(var key in baseline.Records.Keys.Union(candidate.Records.Keys))
        {
            baseline.Records.TryGetValue(key,out var a);candidate.Records.TryGetValue(key,out var b);var anchor=a??b;
            bool container=anchor["driver"]?.GetValue<string>() is "Call" or "Parallel Call";
            string category;var details=new JsonObject();
            if(a==null||b==null)category="execution_path_changed";
            else if(a["completed"]?.GetValue<bool>()!=true||b["completed"]?.GetValue<bool>()!=true)category="incomplete_record";
            else
            {
                var identity=Differences(new JsonArray(a["driver"]?.DeepClone(),a["operator_version"]?.DeepClone()),new JsonArray(b["driver"]?.DeepClone(),b["operator_version"]?.DeepClone()));
                var parameters=Differences(a["parameters"],b["parameters"]);var bindings=Differences(a["bindings"],b["bindings"]);
                var input=Differences(a["before"],b["before"]);var output=Differences(a["outputs"],b["outputs"],true);var state=Differences(a["after"],b["after"]);
                foreach(var item in new[]{("identity",identity),("parameters",parameters),("bindings",bindings),("input_state",input),("outputs",output),("after_state",state)})
                    if(item.Item2.Count>0)details[item.Item1]=System.Text.Json.JsonSerializer.SerializeToNode(item.Item2);
                category=identity.Count>0?"operator_changed":parameters.Count>0?"parameters_changed":input.Count>0?"input_state_changed":bindings.Count>0?"bindings_changed":
                    Unavailable(a)||Unavailable(b)?"evidence_unavailable":!JsonNode.DeepEquals(a["operation_state"],b["operation_state"])?"execution_result_changed":
                    output.Count>0||state.Count>0?"output_changed_with_same_captured_inputs":"matched_captured_evidence";
            }
            records.Add(new JsonObject{["key"]=key,["scope"]=anchor["scope"]?.DeepClone(),["program"]=anchor["program"]?.DeepClone(),
                ["name"]=anchor["name"]?.DeepClone(),["driver"]=anchor["driver"]?.DeepClone(),["sequence"]=anchor["sequence"]?.DeepClone(),
                ["category"]=category,["container"]=container,["details"]=details});
            records[^1]["baseline_state"]=a?["operation_state"]?.DeepClone();records[^1]["candidate_state"]=b?["operation_state"]?.DeepClone();
        }
        var earliest=new JsonArray();foreach(var scope in records.OfType<JsonObject>().Where(r=>r["container"]?.GetValue<bool>()==false).GroupBy(r=>r["scope"].GetValue<string>()))
        {
            var first=scope.OrderBy(r=>r["sequence"].GetValue<int>()).FirstOrDefault(r=>r["category"].GetValue<string>()!="matched_captured_evidence");
            if(first!=null)earliest.Add(first.DeepClone());
        }
        var report=new JsonObject{["schema"]=1,["baseline"]=Path.GetFullPath(baselineDirectory),["candidate"]=Path.GetFullPath(candidateDirectory),
            ["baseline_dll"]=baseline.Manifest["application_dll_sha256"]?.DeepClone(),["candidate_dll"]=candidate.Manifest["application_dll_sha256"]?.DeepClone(),
            ["complete_sessions"]=complete,["absolute_tolerance"]=absoluteTolerance,["relative_tolerance"]=relativeTolerance,
            ["all_captured_evidence_matches"]=complete&&records.Count>0&&records.All(r=>r["category"].GetValue<string>()=="matched_captured_evidence"),
            ["baseline_failed_operations"]=baseline.Records.Values.Count(r=>r["operation_state"]?.GetValue<string>()=="Fail"),
            ["candidate_failed_operations"]=candidate.Records.Values.Count(r=>r["operation_state"]?.GetValue<string>()=="Fail"),
            ["first_observed_difference_per_scope"]=earliest,["records"]=records,
            ["limitations"]=System.Text.Json.JsonSerializer.SerializeToNode(new[]{"First observed difference is not automatically the physical root cause. Parallel scopes are independent.","Missing/unsupported evidence never proves equivalence. Hidden algorithm state, external IO and uncaptured script inputs remain unproven.","Exact hashes compare cloud/image/member bytes. Floating output tolerance is only a reporting threshold, not a manufacturing acceptance specification.","Up to 40 differing paths are listed per section. No path list truncation is reported as equality."})};
        Directory.CreateDirectory(outputDirectory);File.WriteAllText(Path.Combine(outputDirectory,"comparison.json"),report.ToJsonString(ExecutionTraceSession.Json));
        string E(object value)=>WebUtility.HtmlEncode(Convert.ToString(value));
        var html=new StringBuilder("<!doctype html><meta charset='utf-8'><title>逐算子快照对照</title><style>body{font:15px/1.7 Segoe UI,Microsoft YaHei;margin:30px;color:#183950}table{border-collapse:collapse;width:100%}td,th{border:1px solid #cbdce9;padding:9px;text-align:left}pre{white-space:pre-wrap}small{color:#567}</style><h1>逐算子快照对照</h1>");
        html.Append("<p>会话完整："+complete+"；全部已捕获证据匹配："+report["all_captured_evidence_matches"]+"；基准/候选失败步骤："+report["baseline_failed_operations"]+" / "+report["candidate_failed_operations"]+"。证据匹配不表示结果正确；最早观测差异不等于已确认根因。</p><p><a href='comparison.json'>完整JSON证据与阈值</a></p><h2>各调用分支的首个差异</h2><ul>");
        foreach(var row in earliest)html.Append("<li>"+E(row["scope"])+" · "+E(row["name"])+" · "+E(Label(row["category"].GetValue<string>()))+"</li>");
        html.Append("</ul><table><tr><th>调用</th><th>程序 / 工具</th><th>判定</th><th>差异字段</th></tr>");
        foreach(var row in records)html.Append("<tr><td>"+E(row["key"])+"</td><td>"+E(row["program"])+" / "+E(row["name"])+"</td><td>"+E(Label(row["category"].GetValue<string>()))+"</td><td><details><summary>展开</summary><pre>"+E(row["details"].ToJsonString(ExecutionTraceSession.Json))+"</pre></details></td></tr>");
        File.WriteAllText(Path.Combine(outputDirectory,"index.html"),html.Append("</table>").ToString());return report;
    }
    private static string Label(string key)=>key switch
    {
        "parameters_changed"=>"参数不同","bindings_changed"=>"绑定值不同","input_state_changed"=>"输入状态不同",
        "output_changed_with_same_captured_inputs"=>"已捕获输入相同，输出不同","matched_captured_evidence"=>"已捕获证据匹配",
        "execution_path_changed"=>"执行路径不同","operator_changed"=>"工具或版本不同","execution_result_changed"=>"执行状态不同",
        "evidence_unavailable"=>"存在无法捕获的值","incomplete_record"=>"步骤记录未完成",_=>key
    };
}
