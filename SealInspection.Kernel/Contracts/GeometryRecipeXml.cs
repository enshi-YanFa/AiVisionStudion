using System.Diagnostics.Contracts;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace SealInspection.Contracts;

// A portable algorithm recipe. Samples/registration remain independently bound to source files.
public static class GeometryRecipeXml
{
    public static GeometryOptions Load(string path)
    {
        using var reader=XmlReader.Create(path,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
        var root=XDocument.Load(reader).Root??throw new InvalidDataException("XML 配方为空");
        if(root.Name!="SealGeometryRecipe"||(string?)root.Attribute("version")!="2")throw new InvalidDataException("不支持的 XML 配方版本");
        var properties=typeof(GeometryOptions).GetProperties().ToDictionary(p=>p.Name);
        var seen=new HashSet<string>();var options=new GeometryOptions();
        foreach(var node in root.Elements())
        {
            if(!properties.TryGetValue(node.Name.LocalName,out var property)||node.Name.NamespaceName!=""||!seen.Add(property.Name))
                throw new InvalidDataException("未知或重复参数："+node.Name);
            object value=property.PropertyType==typeof(int)?(object)int.Parse(node.Value,CultureInfo.InvariantCulture):double.Parse(node.Value,CultureInfo.InvariantCulture);
            property.SetValue(options,value);
        }
        options.Validate();return options;
    }
    public static void Save(string path,GeometryOptions options)
    {
        options.Validate();path=Path.GetFullPath(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var document=new XDocument(new XDeclaration("1.0","utf-8",null),
            new XElement("SealGeometryRecipe",new XAttribute("version","2"),
            new XComment("试验阈值，单位 mm / mm² / degree；尚未验收。开孔件连续性模板仍需单独标定。"),
            typeof(GeometryOptions).GetProperties().Select(p=>new XElement(p.Name,Convert.ToString(p.GetValue(options),CultureInfo.InvariantCulture)))));
        string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{document.Save(temporary);
            File.Move(temporary,path,true);
        }
        finally
        {if(File.Exists(temporary))
                File.Delete(temporary);}
    }
 

    


    
}
