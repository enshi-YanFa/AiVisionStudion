using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AiVisionStudio.Services;
using OpenCvSharp;

internal static partial class Program
{
    // A fresh loopback PLC and private files. Never bind to the user's devices or edit a recipe.
    private static void GuardedShots()
    {
        using var plc = new Plc();
        var root = Directory.CreateTempSubdirectory("aivs-shots-");
        var engine = new ExecutionEngine();
        try
        {
            string Write(string name, byte[] bytes)
            {
                File.WriteAllBytes(Path.Combine(root.FullName, name), bytes);
                return Convert.ToHexString(SHA256.HashData(bytes));
            }
            string Json(string name, object config) => Write(name, JsonSerializer.SerializeToUtf8Bytes(config));
            using var image = new Mat(80,80,MatType.CV_8UC1,Scalar.Black);
            Cv2.Circle(image,new Point(40,40),10,Scalar.White,-1);
            Write("input.png",image.ImEncode(".png"));
            using var model = new Mat(image,new Rect(24,24,32,32));
            var hash = Write("target.png",model.ImEncode(".png"));
            var table = Json("table.json", new
            {
                width=80, height=80,
                thresholds=new { N=new {score=.8, coreMin=0, coreMax=255, contrast=5} },
                shots=new[]{new {pos=1,points=new[]{new { id="N01",type="N",x=40,y=40 }}}}
            });
            Json("plan.json",new
            {
                schemaVersion=1, revision="test", table="table.json", tableSha256=table,
                width=80,height=80,total=1,pointCount=1,minimumSpacing=5,minimumAnchorDistance=0,
                targetWindow=new {width=40,height=40},anchorWindow=new {width=40,height=40},
                shots=new[]{new {pos=1,points=new {N01="N"}}},
                templates=new { N=new {file="target.png",sha256=hash}},anchorTemplates=Array.Empty<object>()
            });
            Json("view.json",new {Width=80,Height=80,Shots=1});
            engine.Context.ProjectDir=root.FullName;
            engine.Context.Devices = [
                new DeviceProfile {Name="File",Protocol="图像文件",File=Path.Combine(root.FullName,"input.png")},
                new DeviceProfile {Name="PLC",Category="Modbus",Protocol="Modbus TCP",Host="127.0.0.1",Port=plc.Port,Register=10}
            ];
            var trigger=Op("ES Multi Shot Trigger","{Device: PLC, Reply Address: 20, Shots: 1, Require Guards: true, Plan File: plan.json, Image Profile: view.json, NG Directory: results}");
            var camera=Op("ES Device Acquire","{Device: File, IM Out: 0}");
            var judge=Op("ES Presence Check","{Point ID: N01, Score: 0.95, Offset X: 0, Offset Y: 0, Contrast: 15, Gray: 90, Min Score: 0.8, Tolerance: 8, Min Contrast: 10, Gray Min: 0, Gray Max: 92}");
            var check=Op("ES Shot Check","{}");
            void Bind(string point) => check.ParametersRaw=Data("{value: {Point ID: "+point+", Defect: test}, bind: {Pass: {_binded: true, _target: {_uuid: "+judge.Uuid+", _variable: [{_name: Pass}]}}}}");
            var summary=Op("ES Shot Summary","{}");
            var ops=new[]{trigger,camera,judge,check,summary};
            Bind("N01");
            int[][] Cycle(int part=0)
            {
                var start=plc.Writes.Count;
                plc.Input=part==0 ? [0,0,0] : [1,part,1];
                engine.Run(ops,(s,err)=>{if(err)Console.WriteLine("guard: "+s);});
                return plc.Writes.Skip(start).ToArray();
            }
            Expect(Cycle().Single()[0]==1,"guard ready");
            var original=Cycle(1);
            Expect(original.Length==3 && original[1][3]==1 && original[1][4]==0 && original[2][7]==1,"valid ACK and part OK");
            Cycle();
            Bind("N02");
            var invalid=Cycle(2);
            Expect(invalid.Last()[8]==4 && invalid.Last()[7]==0,"unknown point cannot pass");
            Cycle();
            Bind("N01");
            using (var black = new Mat(80,80,MatType.CV_8UC1,Scalar.Black)) Write("input.png",black.ImEncode(".png"));
            var dark=Cycle(2);
            Expect(dark.All(w=>w[3]==0) && dark.Last()[8]==3,"no ACK on dark image");
            Cycle();
            Write("input.png",image.ImEncode(".png"));
            var duplicate=Cycle(2);
            Expect(duplicate.All(w=>w[3]==0) && duplicate.Last()[8]==3,"reject previously captured frame on retry");
            Cycle();
            image.Set<byte>(1,1,100);
            Write("input.png",image.ImEncode(".png"));
            judge.ParametersRaw=Data("{value: {Point ID: N01, Score: 0.95, Offset X: 0, Offset Y: 0, Contrast: 15, Gray: 120, Min Score: 0.8, Tolerance: 8, Min Contrast: 10, Gray Min: 0, Gray Max: 92}}");
            Expect(Cycle(2).Last()[7]==2,"gray NG");
            var file=(string)engine.Context.OpOutputs[summary.Uuid].Get("NG Path");
            Expect(File.Exists(file) && File.Exists(Path.ChangeExtension(file,".json")), "NG archive");
            Cycle();
            File.AppendAllText(Path.Combine(root.FullName,"table.json")," ");
            var changed=Cycle(3);
            Expect(changed.All(w=>w[3]==0) && changed.Last()[8]!=0,"recipe change must block capture");
            var before=plc.Writes.Count;
            try {engine.TestThrough(ops,judge,(_,_)=>{});throw new Exception("TestThrough should be blocked");}
            catch(InvalidOperationException error) when(error.Message.Contains("联机")) {}
            Expect(before==plc.Writes.Count,"test must not write to PLC");
            Console.WriteLine("PASS guarded part, missing ID, dark frame, NG archive, version lock and test isolation");
        }
        finally
        {
            engine.Reset();
            engine.Context.DeviceRuntime.Dispose();
            root.Delete(true);
        }
    }
}
