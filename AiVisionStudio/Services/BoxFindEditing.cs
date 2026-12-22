using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    internal event Action BoxParametersChanged;

    private static bool ShowFindParameter(string key, bool box) => key switch
    {
        BoxSearch.Region or "Line Feature" or "Min Radius" or "Max Radius" or "Target Angle" or "Angle Tolerance"
            or "Min Length" or "Edge Scale" or "Min Coverage" or "Max Fit Error" or "Search Samples"
            or "Max Candidates" or "Candidate Index" or "Display Search Box" or "Display Direction" or "Display Candidates" => box,
        "Region" or "Board Side" or "Use Shielding Area" or "Shielding Area" or "Position Fix" or "Points Information"
            or "Fit Method" or "Ignore Point Count" or "Reduce Ignore Nums" or "Base Point" or "Running Point"
            or "Base Point Display" or "Running Point Display" => !box,
        _ => true
    };

    private static string FindOption(string driver, string name, string value)
    {
        bool circle = driver == BoxSearch.Circle;
        return (name, value) switch
        {
            ("Search Direction", "Forward") => circle ? "从内向外" : "从上到下 ↓",
            ("Search Direction", "Backward") => circle ? "从外向内" : "从下到上 ↑",
            ("Search Direction", "Auto") => "自动（向下或向右）",
            ("Search Direction", "LeftToRight") => "从左到右 →",
            ("Search Direction", "RightToLeft") => "从右到左 ←",
            ("Polarity", BoxSearch.Up) => "由暗到亮",
            ("Polarity", BoxSearch.Down) => "由亮到暗",
            ("Polarity", "All") => "不限明暗",
            ("Selection", "First") => "沿方向第一个",
            ("Selection", "Last") => "沿方向最后一个",
            ("Selection", "Strongest") => "对比度最强",
            ("Selection", "Best") => "综合最优",
            ("Selection", "Largest") => circle ? "半径最大" : "线段最长",
            ("Selection", "Nearest") => "最靠近框中心",
            ("Selection", "All") => "全部（按质量排序）",
            _ => DriverCatalog.Translate(value, driver)
        };
    }

    private static string FindHint(string key) => key switch
    {
        BoxSearch.Mode => "框选后在矩形内自动查找。选择卡尺查找可继续使用原来的卡尺区域和参数。",
        BoxSearch.Region => "在图像上拖动矩形及控制点。取样、平滑、找边均限制在框内。旋转框的角度以顺时针为正。",
        "Search Direction" => "沿蓝色箭头判断明暗和先后。找圆按径向扫描。找线方向跟随矩形旋转，宜横穿目标线。",
        "Polarity" => "沿查找方向比较两侧灰度。例如暗孔向外选由暗到亮，向内选由亮到暗。细线中心以进入线条的一侧为准。",
        "Selection" => "框内有多个目标时决定排序。序号 0 自动选第一个，线按穿过框中心的扫描线排序，圆按半径排序。卡尺按每个采样点选边。",
        "Line Feature" => "明暗分界找材料边界或线的一侧。细线中心要求两侧背景衬托线条，暗到亮选亮线，亮到暗选暗线。",
        "Min Contrast" => "两侧灰度差下限，范围 0 到 255。框选时 0 根据噪声自动筛选，弱对比图可设为 1 到 3。",
        "Min Radius" or "Max Radius" => "圆的半径范围，以原图像素为单位，最大值 0 表示不设上限。请框住完整圆周并留出取样空间。",
        "Target Angle" => "相对框的水平轴，向右下倾斜为正，向右上倾斜为负。水平线 0°，竖线 ±90°。",
        "Angle Tolerance" => "90° 搜索所有角度。多条线交叉时可缩小到 3° 至 10°，只保留目标角度附近的线。",
        "Min Length" => "拟合线段最小长度。0 按搜索范围自动估计，短划痕建议缩小框或降低线长门槛。",
        "Edge Scale" => "设为 0 时根据边缘起伏和框内余量自动选取。找圆时沿半径向两侧取样，靠近框边的部分会缩短半距，结果显示所用的最大半距。手动值固定，密集细边可试 1 到 3 px，缓慢过渡可试 8 到 24 px。",
        "Filter Width" => "平滑核宽度。框选时 1 关闭，偶数向上取奇数，最大 51。噪声大时适度增加，区分细线时减小。",
        "Search Samples" => "沿候选线段或圆周复查的采样位置数。提高可增强抗干扰能力，也会增加耗时。",
        "Min Coverage" => "通过明暗、位置和拟合筛选的采样点占比。0 自动，圆或明暗分界按 80%，细线中心按 50%。遮挡时可降低。",
        "Max Fit Error" => "各有效点到拟合线或圆的距离均方根上限，单位 px。0 按取样半距自动判断，找圆时还会考虑半径。输入正值可指定上限。",
        "Max Candidates" => "保留排序后的前 N 个几何结果。可在候选列表里指定其中一个。",
        "Candidate Index" => "0 由目标选择规则自动决定。指定序号后每帧按当前条件重新排序，序号不存在时报告未找到。",
        _ => null
    };
}
