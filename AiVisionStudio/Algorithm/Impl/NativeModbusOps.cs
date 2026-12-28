using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.IO;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class NativeModbusOp(string driver):IOperator
{
    public string Driver=>driver;
    private static readonly string[] Formats=["Signed","Unsigned","Long AB CD","Long CD AB","Long BA DC","Long DC BA","Float AB CD","Float CD AB","Float BA DC","Float DC BA","Double AB CD EF GH","Double GH EF CD AB","Double BA DC FE HG","Double HG FE DC BA"];
    private static int Width(string format)=>format.StartsWith("Double")?8:format is "Signed" or "Unsigned"?2:4;
    private static int[] Order(string format)=>format is "Signed" or "Unsigned"?[0,1]:format[(format.IndexOf(' ')+1)..].Where(c=>c!=' ').Select(c=>c-'A').ToArray();
    private static int Integer(ParamBag p,string key,int fallback,int minimum,int maximum)
    {
        if(!p.Has(key))return fallback;
        var raw=p.Raw(key);decimal value;
        ArgumentException Invalid()=>new($"Modbus {key} 必须为 {minimum}..{maximum} 范围内的整数");
        if(raw is string text){if(!long.TryParse(text,NumberStyles.Integer,CultureInfo.InvariantCulture,out var parsed))throw Invalid();value=parsed;}
        else
        {
            if(raw is not (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal))throw Invalid();
            if(raw is double d&&(!double.IsFinite(d)||d!=Math.Truncate(d)))throw Invalid();
            if(raw is float f&&(!float.IsFinite(f)||f!=MathF.Truncate(f)))throw Invalid();
            try{value=Convert.ToDecimal(raw,CultureInfo.InvariantCulture);}catch(OverflowException){throw Invalid();}
        }
        if(value<minimum||value>maximum||value!=decimal.Truncate(value))throw Invalid();
        return (int)value;
    }
    public static object Decode(byte[] bytes,string format)
    {
        if(!Formats.Contains(format)||bytes.Length!=Width(format))throw new ArgumentException("Modbus 格式或字节长度无效");var data=new byte[bytes.Length];var order=Order(format);for(int i=0;i<data.Length;i++)data[order[i]]=bytes[i];
        object value=format=="Signed"?(object)(int)BinaryPrimitives.ReadInt16BigEndian(data):format=="Unsigned"?(object)(int)BinaryPrimitives.ReadUInt16BigEndian(data):format.StartsWith("Long")?(object)BinaryPrimitives.ReadInt32BigEndian(data):format.StartsWith("Float")?(object)(double)BinaryPrimitives.ReadSingleBigEndian(data):BinaryPrimitives.ReadDoubleBigEndian(data);
        if(value is double d&&!double.IsFinite(d))throw new InvalidDataException("Modbus 返回非有限浮点数");return value;
    }
    public static byte[] Encode(object value,string format)
    {
        if(!Formats.Contains(format)||value is bool or string||value==null)throw new ArgumentException("Modbus 写入需要有效数字和格式");var number=Convert.ToDouble(value,CultureInfo.InvariantCulture);if(!double.IsFinite(number))throw new ArgumentException("Modbus 数值必须有限");var data=new byte[Width(format)];
        if(format is "Signed" or "Unsigned"||format.StartsWith("Long"))
        {
            var low=format=="Signed"?short.MinValue:format=="Unsigned"?0:int.MinValue;var high=format=="Signed"?short.MaxValue:format=="Unsigned"?ushort.MaxValue:int.MaxValue;
            if(number<low||number>high||number!=Math.Truncate(number))throw new ArgumentException("Modbus 整数超出格式范围");
            if(format=="Signed")BinaryPrimitives.WriteInt16BigEndian(data,(short)number);else if(format=="Unsigned")BinaryPrimitives.WriteUInt16BigEndian(data,(ushort)number);else BinaryPrimitives.WriteInt32BigEndian(data,(int)number);
        }
        else if(format.StartsWith("Float")){if(!float.IsFinite((float)number))throw new ArgumentException("Modbus 单精度浮点溢出");BinaryPrimitives.WriteSingleBigEndian(data,(float)number);}else BinaryPrimitives.WriteDoubleBigEndian(data,number);
        return Order(format).Select(i=>data[i]).ToArray();
    }
    private static IEnumerable<object> RowValues(ParamBag parameters, string key, bool text)
    {
        foreach (string row in parameters.StringList("_input_list"))
        {
            var value = parameters.GroupMember(row, key, text)
                ?? throw new ArgumentException($"Modbus 写入值不存在：{row}.{key}，请填写或绑定当前数据格式对应的值");
            if (value is IList list)
            {
                foreach (var item in list) yield return item;
            }
            else yield return value;
        }
    }

    public bool Run(OpContext ctx,ParamBag p)
    {
        p.Context??=ctx;var write=driver.Contains("Write");
        if(write&&!NativeDeviceRegistration.Active(p))
        {
            if (ctx.Inspection != null) throw new InvalidOperationException("检测回传未激活");
            return true;
        }
        var bits=driver.EndsWith("Bit");var profile=NativeDeviceRegistration.Device(ctx,p).Copy();if(profile.Category!="Modbus")throw new ArgumentException("请选择 Modbus 组设备");
        profile.UnitId=Integer(p,"Slave Address",1,1,255);var address=Integer(p,"Address",0,0,65535);
        var type=p.Str("Type",bits?"Coil":"Holding Register");var allowed=bits?new[]{"Coil","Discrete Input"}:new[]{"Holding Register","Input Register"};if(!allowed.Contains(type))throw new ArgumentException("Modbus 区域无效");
        if(write&&type==allowed[1])throw new NotSupportedException("Modbus 主站不能写入只读离散输入/输入寄存器；请写入线圈/保持寄存器");
        var format = p.Str("Format", "Signed");
        bool textFormat = !bits && format == "String";
        if (!bits && !textFormat && !Formats.Contains(format)) throw new ArgumentException("Modbus 格式无效");
        int width = bits ? 1 : textFormat ? 2 : Width(format);
        var output = new List<object>();
        byte[] Request(byte function,int at,int count,byte[] bytes=null)
        {var packet=new byte[bytes==null?5:6+bytes.Length];packet[0]=function;BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1),(ushort)at);BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(3),(ushort)count);if(bytes!=null){packet[5]=(byte)bytes.Length;bytes.CopyTo(packet,6);}return packet;}
        byte[] Exchange(byte[] request) => DeviceService.ExchangeModbusPduAsync(profile, request, ctx.CancellationToken, ctx.DeviceRuntime).GetAwaiter().GetResult();
        if(!write)
        {
            // 条码必须在一次请求中读完，防止多次读取跨越运控换件。
            int number = Integer(p, "Number", 1, 1, textFormat ? 125 : 65536);
            int units = bits ? 1 : width / 2;
            if ((long)address + (long)number * units > 65536) throw new ArgumentException("Modbus 读取数量越界");
            int expectedBytes = textFormat ? Integer(p, "Expected Bytes", 0, 0, number * 2) : 0;
            byte function = (byte)(bits ? (type == "Coil" ? 1 : 2) : (type == "Holding Register" ? 3 : 4));
            for (int offset = 0; offset < number;)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(number - offset, bits ? 2000 : 125 / units);
                var response = Exchange(Request(function, address + offset * units, count * units));
                int byteCount = bits ? (count + 7) / 8 : count * width;
                if (response.Length != 2 + byteCount || response[1] != byteCount)
                    throw new IOException("Modbus 读取字节数不匹配");
                if (textFormat)
                {
                    string text = ModbusRegisterText.Unpack(response.AsSpan(2), p.Str("String Encoding", "UTF-8"),
                        p.Str("Byte Order", "AB"), expectedBytes);
                    ctx.Vars.Set("Text", text);
                    ctx.OperationSummary = $"已读取 {number} 个寄存器，解码得到 {text.Length} 个字符";
                    output.Add(text);
                }
                else
                {
                    for (int i = 0; i < count; i++)
                        output.Add(bits ? (response[2 + i / 8] & (1 << (i % 8))) != 0
                            : Decode(response.AsSpan(2 + i * width, width).ToArray(), format));
                }
                offset += count;
            }
            ctx.Vars.Set("Values",output);ctx.Vars.Set("Value",output);ctx.Vars.Set("Data",output);
        }
        else
        {
            int limit = p.Bool("Enable Max Number") ? Integer(p, "Max Number", 1, 1, int.MaxValue) : int.MaxValue;
            string key = bits ? "Value" : textFormat ? "String Value"
                : format.StartsWith("Float") || format.StartsWith("Double") ? "Float Value" : "Int Value";
            int capacity = 65536 - address;
            var values = RowValues(p, key, textFormat).Take(Math.Min(limit, capacity + 1)).ToList();
            if (values.Count == 0) throw new ArgumentException("Modbus 没有待写入的值");
            if (values.Count > capacity) throw new ArgumentException("Modbus 写入超出地址范围");

            // Prepare the entire payload before sending the first request. Nothing is truncated to fit.
            byte[] data;
            int quantity, perRequest;
            int payloadBytes = 0;
            if (textFormat)
            {
                int fixedRegisters = Integer(p, "String Registers", 0, 0, 65536);
                data = ModbusRegisterText.Pack(values, p.Str("String Encoding", "UTF-8"),
                    p.Str("Byte Order", "AB"), fixedRegisters, capacity, out payloadBytes);
                quantity = data.Length / 2;
                perRequest = 123;
            }
            else if (bits)
            {
                quantity = values.Count;
                data = new byte[(quantity + 7) / 8];
                for (int i = 0; i < quantity; i++)
                {
                    if (values[i] is not bool bit) throw new ArgumentException("Modbus 位只能写入 bool");
                    if (bit) data[i / 8] |= (byte)(1 << (i % 8));
                }
                perRequest = 1968;
            }
            else
            {
                int words = width / 2;
                if (values.Count > capacity / words) throw new ArgumentException("Modbus 写入超出寄存器地址范围");
                quantity = values.Count * words;
                data = new byte[quantity * 2];
                for (int i = 0; i < values.Count; i++)
                    Encode(values[i], format).CopyTo(data, i * width);
                perRequest = 123 / words * words; // Keep multi-register numeric values in a single request.
            }

            if (!bits && ctx.Inspection?.Product is { } trace)
            {
                // Validate the full address range before sending any part of a multi-frame result.
                ctx.Inspection.CheckAddress(profile, profile.UnitId, address, quantity);
                trace.ExpectWrites((quantity + perRequest - 1) / perRequest);
            }
            for (int offset = 0; offset < quantity;)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(quantity - offset, perRequest);
                var bytes = bits ? data.AsSpan(offset / 8, (count + 7) / 8) : data.AsSpan(offset * 2, count * 2);
                var request = Request((byte)(bits ? 15 : 16), address + offset, count, bytes.ToArray());
                try
                {
                    var response = !bits && ctx.Inspection != null
                        ? ctx.Inspection.Write(ctx, profile, request, address + offset, count,
                            textFormat && offset == 0 && ctx.Inspection.Product != null
                                ? values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToArray() : null)
                        : Exchange(request);
                    if (!response.AsSpan().SequenceEqual(request.AsSpan(0, 5)))
                        throw new IOException("Modbus 写入回执地址或数量不匹配");
                }
                catch (Exception error) when (offset > 0 && error is IOException or TimeoutException or System.Net.Sockets.SocketException)
                {
                    throw new IOException($"Modbus 已确认写入前 {offset} 个{(bits ? "线圈" : "寄存器")}，地址 {address + offset} 的分块未确认：{error.Message}", error);
                }
                offset += count;
            }
            ctx.Vars.Set("Count", values.Count);
            if (!bits) ctx.Vars.Set("RegisterCount", quantity);
            if (textFormat)
                ctx.Vars.Set("Message", $"有效数据 {payloadBytes} 字节，已确认写入 {quantity} 个保持寄存器，完整读回地址 {address}–{address + quantity - 1}。");
        }
        return true;
    }
}
