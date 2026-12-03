using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>Opt-in, lossless state evidence. All writes are confined to a new session directory.</summary>
public sealed class ExecutionTraceSession
{
    public sealed record Ticket(string Key, string File, JsonObject Record);
    private readonly object _gate = new();
    private readonly Dictionary<string,int> _counts = new(StringComparer.Ordinal);
    private readonly List<string> _records = new(), _errors = new();
    private readonly HashSet<string> _pending = new();
    private readonly Dictionary<string,string> _recordHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<PointCloud,JsonNode> _cloudCache = new(ReferenceEqualityComparer.Instance);
    private readonly string _assemblyHash = Hash(File.ReadAllBytes(typeof(ExecutionEngine).Assembly.Location));
    private readonly long _maximumBytes;
    private long _bytes;
    private long _jsonBytes;
    private int _sequence;
    private readonly string _project, _projectHash;
    private bool _disabled;
    public string DirectoryPath { get; }
    public bool HasErrors { get { lock(_gate)return _errors.Count>0; } }
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented=true };

    public ExecutionTraceSession(string directory, string projectPath="", long maximumBytes=512L*1024*1024)
    {
        if(maximumBytes<1024)throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        DirectoryPath=Path.GetFullPath(directory);_maximumBytes=maximumBytes;
        if(Directory.Exists(DirectoryPath))throw new IOException("快照目录已存在，请使用新的会话目录");
        Directory.CreateDirectory(Path.Combine(DirectoryPath,"blobs"));
        _project=projectPath??"";_projectHash=File.Exists(_project)?Hash(File.ReadAllBytes(_project)):null;
        Checkpoint("ready");
    }
    internal static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private void WriteJson(string name,JsonNode value)
    {
        var file=Path.Combine(DirectoryPath,name);var temp=file+".tmp";
        var content=value.ToJsonString(Json);long delta=System.Text.Encoding.UTF8.GetByteCount(content)-(File.Exists(file)?new FileInfo(file).Length:0);
        if(name!="manifest.json"&&_bytes+_jsonBytes+delta>_maximumBytes)throw new IOException("快照达到容量限制；证据已标记不完整");
        File.WriteAllText(temp,content);File.Move(temp,file,true);if(name!="manifest.json")_jsonBytes+=delta;
    }
    public void Checkpoint(string state)
    {
        lock(_gate)try
        {
            WriteJson("manifest.json",new JsonObject
            {
                ["schema"]=1,["state"]=state,["evidence_complete"]=!_disabled&&_errors.Count==0&&_pending.Count==0,["pending_records"]=_pending.Count,
                ["project"]=_project,["project_sha256"]=_projectHash,
                ["application_dll_sha256"]=_assemblyHash,
                ["backend"]="owned",["dotnet"]=Environment.Version.ToString(),["os"]=RuntimeInformation.OSDescription,
                ["processor_count"]=Environment.ProcessorCount,["process_architecture"]=RuntimeInformation.ProcessArchitecture.ToString(),
                ["updated_utc"]=DateTime.UtcNow.ToString("O"),["blob_bytes"]=_bytes,["metadata_bytes"]=_jsonBytes,["maximum_bytes"]=_maximumBytes,
                ["records"]=JsonSerializer.SerializeToNode(_records),["errors"]=JsonSerializer.SerializeToNode(_errors),
                ["record_sha256"]=JsonSerializer.SerializeToNode(_recordHashes),
                ["limits"]=JsonSerializer.SerializeToNode(new[]{"Snapshots capture in-memory image/cloud/profile pools, globals, recipe and tracked input files. Direct script file/clock/network/device reads and algorithm private state are not fully captured.","Pointset members and all image slots are stored. Display-only overlays are outside this calculation snapshot.","Enabled recording adds synchronous I/O; reported execution time is not a performance benchmark.","Parallel scopes are compared separately; sequence alone does not establish ordering across branches."})
            });
        }
        catch(Exception ex){_disabled=true;_errors.Add("manifest: "+ex.Message);}
    }
    private JsonObject Blob(byte[] bytes,string encoding)
    {
        var hash=Hash(bytes);var relative="blobs/"+hash+".bin";var file=Path.Combine(DirectoryPath,relative);
        if(!File.Exists(file))
        {
            if(_bytes+_jsonBytes+bytes.LongLength>_maximumBytes)throw new IOException("快照达到容量限制；证据已标记不完整");
            File.WriteAllBytes(file,bytes);_bytes+=bytes.LongLength;
        }
        return new JsonObject{["blob"]=relative,["sha256"]=hash,["bytes"]=bytes.LongLength,["encoding"]=encoding};
    }
    private JsonObject Numbers(int count,Action<BinaryWriter> write,string encoding,int elementSize=4)
    {
        if((long)count*elementSize>_maximumBytes)throw new IOException("单份数据超过快照容量限制");
        using var stream=new MemoryStream(checked(count*elementSize));using var writer=new BinaryWriter(stream);
        write(writer);return Blob(stream.ToArray(),encoding);
    }
    private JsonNode Cloud(PointCloud c)
    {
        if(c==null)return null;
        if(_cloudCache.TryGetValue(c,out var existing))return existing.DeepClone();
        if(c.Y.Count!=c.Count||c.Z.Count!=c.Count||c.I.Count!=c.Count)throw new InvalidDataException("点云分量长度不一致");
        var result=new JsonObject{["kind"]="cloud",["count"]=c.Count,
            ["xyzi"]=Numbers(c.Count,w=>{for(int i=0;i<c.Count;i++){w.Write(c.X[i]);w.Write(c.Y[i]);w.Write(c.Z[i]);w.Write(c.I[i]);}},"ordered XYZI float32 little-endian",16),
            ["raster"]=Value(c.Raster),["ordered_grid"]=Value(c.OrderedGrid),["colors_rgb"]=Value(c.ColorsRgb),
            ["display_indices"]=Value(c.DisplayIndices),["display_scalars"]=Value(c.DisplayScalars),
            ["display_scalar_name"]=c.DisplayScalarName,["display_min"]=Value(c.DisplayMin),["display_max"]=Value(c.DisplayMax)};
        _cloudCache[c]=result.DeepClone();return result;
    }
    private JsonNode Value(object value,int depth=0)
    {
        if(value==null)return new JsonObject{["kind"]="null"};
        if(depth>32)return new JsonObject{["kind"]="unavailable",["reason"]="depth_limit"};
        if(value is bool boolean)return new JsonObject{["kind"]="bool",["value"]=boolean};
        if(value is string or char or Enum)return new JsonObject{["kind"]="string",["value"]=value.ToString()};
        if(value is byte or sbyte or short or ushort or int or uint or long or ulong)
            return new JsonObject{["kind"]="int",["value"]=Convert.ToString(value,CultureInfo.InvariantCulture)};
        if(value is float or double or decimal)
        {
            double n=Convert.ToDouble(value,CultureInfo.InvariantCulture);
            return new JsonObject{["kind"]="float",["value"]=double.IsFinite(n)?JsonValue.Create(n):JsonValue.Create(n.ToString(CultureInfo.InvariantCulture))};
        }
        if(value is PointCloud cloud)return Cloud(cloud);
        if(value is PointSet3D set)return new JsonObject{["kind"]="pointset",["count"]=set.Count,["source"]=Cloud(set.Source),
            ["indices"]=Numbers(set.Count,w=>{foreach(int i in set.Indices)w.Write(i);},"int32 little-endian")};
        if(value is Mat image)
        {
            if(image.Empty())return new JsonObject{["kind"]="image",["empty"]=true};
            long size=(long)image.Rows*image.Cols*image.ElemSize();if(size>_maximumBytes||size>int.MaxValue)throw new IOException("图像超过快照容量限制");
            int rowBytes=checked(image.Cols*image.ElemSize());var bytes=new byte[(int)size];
            int rows=image.Rows;for(int row=0;row<rows;row++)Marshal.Copy(image.Ptr(row),bytes,row*rowBytes,rowBytes);
            return new JsonObject{["kind"]="image",["width"]=image.Cols,["height"]=image.Rows,["cv_type"]=image.Type().ToString(),["pixels"]=Blob(bytes,"packed rows; native OpenCV element layout")};
        }
        if(value is int[] ints)return new JsonObject{["kind"]="int_array",["count"]=ints.Length,["data"]=Numbers(ints.Length,w=>{foreach(var n in ints)w.Write(n);},"int32 little-endian")};
        if(value is uint[] uints)return new JsonObject{["kind"]="uint_array",["count"]=uints.Length,["data"]=Numbers(uints.Length,w=>{foreach(var n in uints)w.Write(n);},"uint32 little-endian")};
        if(value is float[] floats)return new JsonObject{["kind"]="float_array",["count"]=floats.Length,["data"]=Numbers(floats.Length,w=>{foreach(var n in floats)w.Write(n);},"float32 little-endian")};
        if(value is VarPool pool)return Value(pool.All,depth+1);
        if(value is IDictionary map)
        {
            var fields=new JsonObject();foreach(var key in map.Keys.Cast<object>().OrderBy(k=>k.ToString(),StringComparer.Ordinal))fields[key.ToString()]=Value(map[key],depth+1);
            return new JsonObject{["kind"]="group",["fields"]=fields};
        }
        if(value is IEnumerable list)
        {
            var items=new JsonArray();foreach(var item in list){if(items.Count>=100000)throw new IOException("快照数组超过100000项");items.Add(Value(item,depth+1));}
            return new JsonObject{["kind"]="array",["items"]=items};
        }
        if(value is Delegate)return new JsonObject{["kind"]="unavailable",["reason"]="delegate"};
        var properties=new JsonObject();var type=value.GetType();
        // Do not execute arbitrary getters (notably Lazy.Value or plugin code) just
        // to record diagnostics. Known algorithm geometry records are plain data.
        if(!type.IsValueType&&!(type.Namespace?.StartsWith("AiVisionStudio.Algorithm",StringComparison.Ordinal)??false))
            return new JsonObject{["kind"]="unavailable",["reason"]="unsupported reference type: "+type.FullName};
        foreach(var f in type.GetFields(BindingFlags.Public|BindingFlags.Instance).OrderBy(f=>f.Name,StringComparer.Ordinal))properties[f.Name]=Value(f.GetValue(value),depth+1);
        foreach(var p in type.GetProperties(BindingFlags.Public|BindingFlags.Instance).Where(p=>p.CanRead&&p.GetIndexParameters().Length==0).OrderBy(p=>p.Name,StringComparer.Ordinal))
            try{properties[p.Name]=Value(p.GetValue(value),depth+1);}catch(Exception ex){properties[p.Name]=new JsonObject{["kind"]="unavailable",["reason"]=ex.Message};}
        return properties.Count>0?new JsonObject{["kind"]="group",["fields"]=properties}:new JsonObject{["kind"]="unavailable",["reason"]=type.FullName};
    }
    private JsonNode State(OpContext ctx)
    {
        var clouds=new JsonObject();foreach(var entry in ctx.Clouds.All.OrderBy(k=>k.Key))clouds[entry.Key.ToString()]=new JsonObject{["cloud"]=Cloud(entry.Value),["pointsets"]=Value(ctx.Clouds.GetPointSets(entry.Key))};
        var images=new JsonObject();foreach(var entry in ctx.Images.All.OrderBy(k=>k.Key))images[entry.Key.ToString()]=new JsonObject{["image"]=Value(entry.Value),["depth_geometry"]=Value(ctx.Images.GetDepthGeometry(entry.Key))};
        var profiles=new JsonObject();foreach(var entry in ctx.Profiles.OrderBy(k=>k.Key))profiles[entry.Key.ToString()]=Value(entry.Value);
        var files=new JsonObject();foreach(var entry in ctx.InputFiles.OrderBy(k=>k.Key,StringComparer.Ordinal))
            files[entry.Key]=new JsonObject{["path"]=entry.Value,["content"]=File.Exists(entry.Value)?FileBlob(entry.Value):new JsonObject{["kind"]="unavailable",["reason"]="tracked input missing"}};
        return new JsonObject{["clouds"]=clouds,["images"]=images,["profiles"]=profiles,["globals"]=Value(ctx.Globals),
            ["recipe_path"]=ctx.RecipePath,["recipe"]=File.Exists(ctx.RecipePath)?FileBlob(ctx.RecipePath):null,["tracked_files"]=files};
    }
    private JsonNode FileBlob(string path)
    {if(new FileInfo(path).Length>_maximumBytes)throw new IOException("输入文件超过快照容量限制");return Blob(File.ReadAllBytes(path),"original file bytes");}
    private void Failed(Exception ex,OpContext ctx)
    {_disabled=true;_errors.Add(ex.GetType().Name+": "+ex.Message);ctx.Log("快照记录中断："+ex.Message,false);Checkpoint("incomplete");}
    internal void MissingOperation(Operation op,Exception ex,OpContext ctx)
    {lock(_gate)if(!_disabled)Failed(new InvalidDataException("工具在输入快照前失败："+op.Name+"："+ex.Message),ctx);}
    internal Ticket Begin(string scope,string program,Operation op,ParamBag p,OpContext ctx)
    {
        lock(_gate)
        {
            if(_disabled)return null;
            try
            {
                _cloudCache.Clear();
                string prefix=scope+"/"+op.Uuid;int occurrence=_counts.GetValueOrDefault(prefix)+1;_counts[prefix]=occurrence;
                string key=prefix+"#"+occurrence,file=(++_sequence).ToString("D6")+".json";
                var bindings=new JsonObject();
                foreach(var name in p.Bindings.Keys.Concat(p.Globals.Keys).Distinct().OrderBy(n=>n,StringComparer.Ordinal))
                {
                    JsonNode resolved;try{resolved=Value(p.Bound(name));}catch(Exception ex){resolved=new JsonObject{["kind"]="unavailable",["reason"]=ex.Message};}
                    bindings[name]=new JsonObject{["value"]=resolved,["source_uuid"]=p.Bindings.TryGetValue(name,out var binding)?binding.Uuid:null,
                        ["path"]=p.BindingPaths.TryGetValue(name,out var path)?JsonSerializer.SerializeToNode(path):null,
                        ["global"]=p.Globals.GetValueOrDefault(name),["global_index"]=p.GlobalIndices.TryGetValue(name,out var index)?index:null};
                }
                var record=new JsonObject{["key"]=key,["scope"]=scope,["sequence"]=_sequence,["occurrence"]=occurrence,
                    ["program"]=program,["uuid"]=op.Uuid,["driver"]=op.Driver,["name"]=op.Name,["operator_version"]=op.Version,
                    ["parameters"]=Value(p.LiteralValues),["bindings"]=bindings,["before"]=State(ctx),["completed"]=false};
                WriteJson(file,record);_recordHashes[file]=Hash(File.ReadAllBytes(Path.Combine(DirectoryPath,file)));_records.Add(file);_pending.Add(key);return new(key,file,record);
            }
            catch(Exception ex){Failed(ex,ctx);return null;}
        }
    }
    internal void End(Ticket ticket,Operation op,OpContext ctx)
    {
        if(ticket==null)return;
        lock(_gate)
        {
            if(_disabled)return;
            try
            {
                _cloudCache.Clear();
                ticket.Record["after"]=State(ctx);ticket.Record["outputs"]=Value(ctx.OpOutputs.GetValueOrDefault(op.Uuid));
                ticket.Record["operation_state"]=op.State.ToString();ticket.Record["error"]=op.ErrorMessage;ticket.Record["completed"]=true;
                WriteJson(ticket.File,ticket.Record);_recordHashes[ticket.File]=Hash(File.ReadAllBytes(Path.Combine(DirectoryPath,ticket.File)));_pending.Remove(ticket.Key);Checkpoint("recording");
            }
            catch(Exception ex){Failed(ex,ctx);}
        }
    }
}
