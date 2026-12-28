using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>A branch owns one object graph. Arrays retain their element types, and
/// shared point clouds remain shared within that branch, never across branches.</summary>
internal sealed class ExecutionValueSnapshot : IDisposable
{
    private readonly Dictionary<object,object> copies=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Mat> images=new(ReferenceEqualityComparer.Instance);
    private static readonly ConcurrentDictionary<Type,FieldInfo[]> Fields=new();
    private static readonly MethodInfo Memberwise=typeof(object).GetMethod("MemberwiseClone",BindingFlags.NonPublic|BindingFlags.Instance);
    private readonly CancellationToken token;
    public ExecutionValueSnapshot(CancellationToken token=default)=>this.token=token;
    private static bool Atomic(Type type)=>type.IsPrimitive||type.IsEnum||type==typeof(string)||type==typeof(decimal)||type==typeof(DateTime)||type==typeof(DateTimeOffset)||type==typeof(TimeSpan)||type==typeof(Guid)||type==typeof(Uri)||typeof(Type).IsAssignableFrom(type);
    private static FieldInfo[] DataFields(Type type)=>Fields.GetOrAdd(type,t=>{
        var fields=new List<FieldInfo>();for(;t!=null&&t!=typeof(object);t=t.BaseType)fields.AddRange(t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly));return fields.ToArray();
    });
    public T Copy<T>(T source) where T:class => (T)CopyValue(source);
    public VarPool Pool(VarPool source)
    {
        if(copies.TryGetValue(source,out var found))return (VarPool)found;
        bool sensitive=source.All is Dictionary<string,object> dictionary&&dictionary.Comparer.Equals(StringComparer.Ordinal);
        var result=new VarPool(sensitive);copies[source]=result;
        foreach(var item in source.All)result.Set(item.Key,CopyValue(item.Value));return result;
    }
    public object CopyValue(object value)
    {
        token.ThrowIfCancellationRequested();
        if(value==null)return null;var type=value.GetType();if(Atomic(type))return value;
        if(value is JsonElement json)return json.Clone();
        if(copies.TryGetValue(value,out var prior))return prior;
        if(value is VarPool pool)return Pool(pool);
        if(value is Mat image){var clone=image.Clone();copies[value]=clone;images.Add(clone);return clone;}
        if(value is Delegate||value is Task||value is IDisposable||value is System.Runtime.InteropServices.SafeHandle||value is IOperator)
            throw new NotSupportedException("并行输入包含不可共享的运行时资源："+type.FullName);
        if(value is Array array)
        {
            var clone=(Array)array.Clone();copies[value]=clone;
            if(Atomic(type.GetElementType()))return clone;
            var indices=new int[array.Rank];
            void CopyDimension(int dimension){for(int i=array.GetLowerBound(dimension);i<=array.GetUpperBound(dimension);i++){indices[dimension]=i;if(dimension+1<array.Rank)CopyDimension(dimension+1);else clone.SetValue(CopyValue(array.GetValue(indices)),indices);}}
            CopyDimension(0);return clone;
        }
        // The common dense payloads avoid per-element boxing/reflection.
        object dense=value switch {List<float> f=>new List<float>(f),List<double> d=>new List<double>(d),List<int> i=>new List<int>(i),List<byte> b=>new List<byte>(b),List<uint> u=>new List<uint>(u),List<bool> b=>new List<bool>(b),_=>null};
        if(dense!=null){copies[value]=dense;return dense;}
        if(value is IDictionary map)
        {
            IDictionary clone=null;var comparer=type.GetProperty("Comparer")?.GetValue(value);
            if(comparer!=null){var constructor=type.GetConstructors().FirstOrDefault(c=>c.GetParameters() is [{ParameterType:var p}]&&p.IsInstanceOfType(comparer));if(constructor!=null)clone=constructor.Invoke([comparer]) as IDictionary;}
            clone??=type.GetConstructor(Type.EmptyTypes)?.Invoke(null) as IDictionary;
            if(clone==null||clone.IsReadOnly)throw new NotSupportedException("并行输入字典不可复制："+type.FullName);
            copies[value]=clone;foreach(DictionaryEntry item in map)clone.Add(CopyValue(item.Key),CopyValue(item.Value));return clone;
        }
        if(value is IList list&&!list.IsReadOnly&&!list.IsFixedSize)
        {
            var clone=(type.GetConstructor([typeof(int)])?.Invoke([list.Count])??type.GetConstructor(Type.EmptyTypes)?.Invoke(null)) as IList;
            if(clone==null)throw new NotSupportedException("并行输入列表不可复制："+type.FullName);
            copies[value]=clone;foreach(var item in list)clone.Add(CopyValue(item));return clone;
        }
        // Only application data contracts and harmless collection wrappers are
        // copied reflectively. Locks, sessions, WPF objects and arbitrary services
        // must not silently cross a branch boundary.
        bool contract=type.Namespace?.StartsWith("AiVisionStudio.Algorithm",StringComparison.Ordinal)==true||type.Namespace?.StartsWith("SealInspection.Contracts",StringComparison.Ordinal)==true||type.FullName=="SealInspection.Geometry.GeometryPreparation+Prepared";
        bool wrapper=type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(System.Collections.ObjectModel.ReadOnlyCollection<>);
        bool valueRecord=type.IsValueType&&DataFields(type).All(f=>Atomic(f.FieldType));
        if(valueRecord)return value;
        if(!contract&&!wrapper)throw new NotSupportedException("并行输入类型尚未定义隔离复制规则："+type.FullName);
        var result=Memberwise.Invoke(value,null);copies[value]=result;
        foreach(var field in DataFields(type))field.SetValue(result,CopyValue(field.GetValue(value)));
        return result;
    }
    public void ReleaseImages(IEnumerable<Mat> transferred){foreach(var image in transferred)images.Remove(image);}
    public HashSet<Mat> TakeImages(){var owned=new HashSet<Mat>(images,ReferenceEqualityComparer.Instance);images.Clear();return owned;}
    public void Dispose(){foreach(var image in images)image.Dispose();images.Clear();copies.Clear();}
    // During branch cleanup a broken output sequence must not hide images in
    // unrelated outputs. Normal callers still fail on the first invalid value.
    public static HashSet<Mat> FindImages(IEnumerable<object> roots, Action<Exception> onError = null)
    {
        var found=new HashSet<Mat>(ReferenceEqualityComparer.Instance);var visited=new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Visit(object value)
        {
            if(value==null||Atomic(value.GetType())||!visited.Add(value))return;
            if(value is Mat image){found.Add(image);return;}
            try
            {
                if(value is VarPool pool){foreach(var v in pool.All.Values)Visit(v);return;}
                if(value is IDictionary map){foreach(DictionaryEntry item in map)Visit(item.Value);return;}
                var type=value.GetType();if(value is Array array&&Atomic(type.GetElementType()))return;
                if(type.IsGenericType&&type.GetGenericArguments().All(Atomic)&&value is IEnumerable)return;
                if(value is IEnumerable list){foreach(var item in list)Visit(item);return;}
                if(type.Namespace?.StartsWith("AiVisionStudio.Algorithm",StringComparison.Ordinal)==true||type.Namespace?.StartsWith("SealInspection.",StringComparison.Ordinal)==true)
                    foreach(var field in DataFields(type))Visit(field.GetValue(value));
            }
            catch (Exception error) when (onError != null) { onError(error); }
        }
        foreach(var root in roots)Visit(root);return found;
    }
    public static bool Equivalent(object left,object right)
    {
        var visited=new Dictionary<object,HashSet<object>>(ReferenceEqualityComparer.Instance);
        bool Equal(object a,object b)
        {
            if(ReferenceEquals(a,b))return true;if(a==null||b==null)return false;
            if(Atomic(a.GetType())||Atomic(b.GetType()))return Equals(a,b);
            if(!visited.TryGetValue(a,out var seen))visited[a]=seen=new(ReferenceEqualityComparer.Instance);
            if(!seen.Add(b))return true;
            if(a is Mat am&&b is Mat bm)return am.Type()==bm.Type()&&am.Size()==bm.Size()&&Cv2.Norm(am,bm,NormTypes.INF)==0;
            if(a is VarPool av&&b is VarPool bv)return Equal(av.All,bv.All);
            if(a is IDictionary ad&&b is IDictionary bd)return ad.Count==bd.Count&&ad.Keys.Cast<object>().All(k=>bd.Contains(k)&&Equal(ad[k],bd[k]));
            if(a is IReadOnlyDictionary<string,object> ar&&b is IReadOnlyDictionary<string,object> br)return ar.Count==br.Count&&ar.All(k=>br.TryGetValue(k.Key,out var v)&&Equal(k.Value,v));
            if(a is Array aa&&b is Array ba)
            {
                if(aa.Rank!=ba.Rank||Enumerable.Range(0,aa.Rank).Any(d=>aa.GetLength(d)!=ba.GetLength(d)||aa.GetLowerBound(d)!=ba.GetLowerBound(d)))return false;
                return aa.Cast<object>().Zip(ba.Cast<object>()).All(p=>Equal(p.First,p.Second));
            }
            if(a is IList al&&b is IList bl)return al.Count==bl.Count&&al.Cast<object>().Zip(bl.Cast<object>()).All(p=>Equal(p.First,p.Second));
            if(a.GetType()!=b.GetType())return false;
            if(a is JsonElement aj&&b is JsonElement bj)return aj.GetRawText()==bj.GetRawText();
            var type=a.GetType();
            if(type.Namespace?.StartsWith("AiVisionStudio.Algorithm",StringComparison.Ordinal)==true||type.Namespace?.StartsWith("SealInspection.",StringComparison.Ordinal)==true)
                return DataFields(type).All(field=>Equal(field.GetValue(a),field.GetValue(b)));
            return Equals(a,b);
        }
        return Equal(left,right);
    }
}

/// <summary>Only output Mats not owned by an IM pool are retained, one current
/// batch per call site; replace/reset disposes the previous batch.</summary>
internal sealed class ParallelOutputImages : IDisposable
{
    private HashSet<Mat> images=new(ReferenceEqualityComparer.Instance);
    public void Replace(HashSet<Mat> next,IEnumerable<Mat> poolImages)
    {
        var protectedImages=new HashSet<Mat>(poolImages,ReferenceEqualityComparer.Instance);
        foreach(var old in images)if(!next.Contains(old)&&!protectedImages.Contains(old))old.Dispose();
        next.ExceptWith(protectedImages);images=next;
    }
    public void Dispose(){foreach(var image in images)image.Dispose();images.Clear();}
    public void Release(IEnumerable<Mat> transferred)=>images.ExceptWith(transferred);
}

internal sealed class ExecutionOutputImages : IDisposable
{
    private readonly Dictionary<string,ParallelOutputImages> owners=new(StringComparer.Ordinal);
    public void Replace(string key,HashSet<Mat> images,IEnumerable<Mat> poolImages)
    {if(!owners.TryGetValue(key,out var owner))owners[key]=owner=new();owner.Replace(images,poolImages);}
    public void Release(IEnumerable<Mat> transferred){foreach(var owner in owners.Values)owner.Release(transferred);}
    public void PurgeOwner(string uuid)
    {
        foreach(var key in owners.Keys.Where(k=>k=="program-summary:"+uuid||k=="parallel-values:"+uuid||k.StartsWith("parallel-summary:"+uuid+"/",StringComparison.Ordinal)).ToArray())
        {owners[key].Dispose();owners.Remove(key);}
    }
    public void Dispose(){foreach(var owner in owners.Values)owner.Dispose();owners.Clear();}
}
