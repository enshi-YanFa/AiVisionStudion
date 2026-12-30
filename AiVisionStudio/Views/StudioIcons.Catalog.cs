namespace AiVisionStudio.Views;

internal static partial class StudioIcons
{
    // Use stable driver IDs, independent of the project, display language and operator aliases.
    private static readonly Dictionary<string, Icon> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        // Tool tree folders and window controls have their own namespaces.
        ["@2D"] = new("image", Aqua),
        ["@File"] = new("folder", Gold),
        ["@ROI"] = new("roi", Orange),
        ["@Filter"] = new("filter", Aqua),
        ["@Color"] = new("color", Pink),
        ["@Geometry"] = new("geometry", Aqua),
        ["@Measure"] = new("caliper", Mint),
        ["@Objects"] = new("match", Violet),
        ["@Positioning"] = new("target", Orange),
        ["@Recognition"] = new("qr", Violet),
        ["@Rendering"] = new("fitLine", Aqua),
        ["@Integrate"] = new("layers", Mint),
        ["@Display"] = new("monitor", Sky),
        ["@Seal Inspection"] = new("seal", Mint, "check"),
        ["@Seal Pipeline"] = new("seal", Mint),
        ["@3D"] = new("cube", Sky),
        ["@Inference"] = new("brain", Sky, "cube"),
        ["@Convertion"] = new("cloud", Sky, "swap"),
        ["@Guidance"] = new("robot", Orange),
        ["@Measurement"] = new("ruler", Mint),
        ["@Profile"] = new("profile", Aqua),
        ["@Capture"] = new("camera", Sky),
        ["@Sensor"] = new("laser", Sky),
        ["@Communication"] = new("network", Aqua),
        ["@ASCII"] = new("bubble", Aqua),
        ["@I/O"] = new("signal", Aqua),
        ["@Modbus"] = new("serial", Aqua),
        ["@PLC"] = new("plc", Aqua),
        ["@Logic"] = new("branch", Gold),
        ["@Script"] = new("code", Pink),
        ["@Variable"] = new("variable", Violet),
        ["@2D Advanced"] = new("image", Aqua, "star"),
        ["@Defect"] = new("defect", Red),
        ["@Computation"] = new("arithmetic", Aqua),
        ["@AI"] = new("brain", Pink),
        ["@AIDI"] = new("brain", Pink, "A"),
        ["@TYDI AI"] = new("brain", Pink, "T"),
        ["@HALCON"] = new("brain", Pink, "H"),
        ["@缺陷分割"] = new("segment", Pink),
        ["@Multi Shot"] = new("burst", Orange),
        ["@ES Devices"] = new("plug", Mint),
        ["@Inspection Checks"] = new("checklist", Mint),

        ["#new"] = new("new", Aqua),
        ["#open"] = new("folder", Gold),
        ["#save"] = new("save", Sky),
        ["#saveAs"] = new("save", Sky, "edit"),
        ["#undo"] = new("undo", Gold),
        ["#redo"] = new("redo", Gold),
        ["#run"] = new("play", Mint),
        ["#stop"] = new("stop", Red),
        ["#step"] = new("step", Sky),
        ["#cycle"] = new("repeat", Mint),
        ["#delete"] = new("trash", Red),
        ["#log"] = new("list", Sky),
        ["#parameters"] = new("sliders", Orange),
        ["#hmi"] = new("monitor", Mint),
        ["#layout"] = new("layout", Sky),
        ["#window"] = new("image", Aqua, "plus"),
        ["#tiles"] = new("tiles", Aqua),
        ["#globals"] = new("variable", Violet, "edit"),
        ["#recipes"] = new("book", Gold),
        ["#devices"] = new("plug", Mint, "edit"),
        ["#values"] = new("variable", Violet),
        ["#outputs"] = new("parallel", Sky),
        ["#info"] = new("info", Aqua),
        ["#render"] = new("image", Aqua),
        ["#results"] = new("eye", Mint),
        ["#bounds"] = new("cube", Sky),
        ["#fit"] = new("fit", Aqua),
        ["#screenshot"] = new("camera", Gold),
        ["#range"] = new("range", Orange),
        ["#axes"] = new("axes", Mint),
        ["#camera"] = new("video", Sky),
        ["#pan"] = new("pan", Aqua),
        ["#rotate"] = new("rotate", Aqua),
        ["#obb"] = new("obb", Violet),
        ["#measure"] = new("ruler", Gold),
        ["#close"] = new("close", Red),
        ["#maximize"] = new("maximize", Aqua),
        ["#⚙"] = new("gear", Aqua),
        ["#tools"] = new("tools", Orange),
        ["#flow"] = new("flow", Mint),
        ["#hide"] = new("hide", Sky),
        ["#search"] = new("search", Aqua),
        ["#bind"] = new("link", Aqua),
        ["#draw"] = new("roi", Orange, "edit"),
        ["#preview"] = new("layers", Sky),
        ["#reset"] = new("undo", Orange),

        // Compatibility operator registered directly by the engine.
        ["Judge"] = new("branch", Gold, "check"),

        // 2D
        ["DL Weld Gap Segmentation"] = new("segment", Pink, "gap"),

        // 2D Advanced|Color
        ["2D Color Convert"] = new("color", Pink, "swap"),
        ["2D Color Measure"] = new("color", Pink, "ruler"),
        ["2D Color Recognition"] = new("color", Pink, "check"),

        // 2D Advanced|Computation
        ["2D Calib Trans"] = new("grid", Sky, "swap"),
        ["2D Unit Conversion"] = new("ruler", Sky, "swap"),

        // 2D Advanced|Defect
        ["2D Arc Edge Defect Detection"] = new("arc", Red, "alert"),
        ["2D Arc Pair Defect Detection"] = new("arcPair", Red, "alert"),
        ["2D Edge Model Defect Detection"] = new("edge", Red, "alert"),
        ["2D Edge Pair Model Defect Detection"] = new("pair", Red, "alert"),
        ["2D Edge Pair Position Trend Analysis"] = new("pair", Red, "trend"),
        ["2D Edge Position Trend Analysis"] = new("edge", Red, "trend"),
        ["2D Line Edge Defect Detection"] = new("line", Red, "alert"),
        ["2D Line Edge Pair Defect Detection"] = new("lines", Red, "alert"),
        ["2D Surface Defect Filter"] = new("defect", Red, "filter"),

        // 2D Advanced|Filter
        ["2D Geometric Transformation"] = new("geometry", Aqua, "swap"),
        ["2D Image Affine Transform"] = new("affine", Aqua),
        ["2D Image Arithmetic"] = new("arithmetic", Aqua, "star"),
        ["2D Image Binary"] = new("binary", Aqua, "star"),
        ["2D Image Correct Manual"] = new("grid", Aqua, "edit"),
        ["2D Image Correction"] = new("grid", Aqua, "check"),
        ["2D Image Enhancement"] = new("sun", Aqua, "plus"),
        ["2D Image Filter"] = new("filter", Aqua),
        ["2D Image Frame Mean"] = new("layers", Aqua, "mean"),
        ["2D Highlight Suppression"] = new("sun", Aqua, "down"),
        ["2D Lighting Correction"] = new("sun", Aqua, "equal"),
        ["2D Adaptive Denoising"] = new("filter", Aqua, "minus"),
        ["2D Local Contrast"] = new("contrast", Aqua, "grid"),
        ["2D Defect Enhancement"] = new("defect", Aqua, "plus"),
        ["2D Exposure Fusion"] = new("layers", Aqua, "merge"),
        ["2D Image Inverse Affine Transformation"] = new("affine", Aqua, "undo"),
        ["2D Image Morphology"] = new("dilate", Aqua, "swap"),
        ["2D Image Normalize"] = new("contrast", Aqua, "equal"),
        ["2D Image Region Copy"] = new("roi", Aqua, "copy"),
        ["2D Image Resize"] = new("resize", Aqua, "star"),
        ["2D Image Sharpness"] = new("sharpen", Aqua, "star"),
        ["2D Image Stitch"] = new("stitch", Aqua),
        ["2D Image Stitch Template Config"] = new("stitch", Aqua, "edit"),
        ["2D Polar Warp"] = new("polar", Aqua),
        ["2D Shade Correct"] = new("sun", Aqua, "minus"),

        // 2D Advanced|Geometry
        ["2D Caliper Tool"] = new("caliper", Aqua),
        ["2D Circle Find"] = new("circle", Aqua, "star"),
        ["2D Cross Point Find"] = new("intersect", Aqua, "star"),
        ["2D Edge Find"] = new("edge", Aqua),
        ["2D Ellipse Find"] = new("ellipse", Aqua, "star"),
        ["2D Line Find"] = new("line", Aqua, "star"),
        ["2D Multi Line Find"] = new("lines", Aqua),
        ["2D Pair Line Find"] = new("pair", Aqua, "star"),
        ["2D Peak Find"] = new("peak", Aqua),
        ["2D Rectangle Find"] = new("rectangle", Aqua),

        // 2D Advanced|Measure
        ["2D C2C Measure"] = new("c2c", Mint, "star"),
        ["2D Hist Tool"] = new("hist", Mint),
        ["2D L2C Measure"] = new("l2c", Mint, "star"),
        ["2D L2L Measure"] = new("gap", Mint, "star"),
        ["2D Luminance Measurement"] = new("sun", Mint),
        ["2D P2C Measure"] = new("p2c", Mint, "star"),
        ["2D P2L Measure"] = new("p2l", Mint, "star"),
        ["2D P2P Measure"] = new("distance", Mint, "star"),
        ["2D Pixel Count"] = new("pixels", Mint),
        ["2D Spacing Detection"] = new("spacing", Mint),

        // 2D Advanced|Objects
        ["2D Blob Find"] = new("blob", Violet, "star"),
        ["2D Contour Pat Match"] = new("contour", Violet, "search"),
        ["2D Contour Pattern"] = new("contour", Violet, "plus"),
        ["2D Fast Feature Pat Match"] = new("feature", Violet, "search"),
        ["2D Fast Feature Pattern"] = new("feature", Violet, "plus"),
        ["2D Gray Pat Match"] = new("contrast", Violet, "search"),
        ["2D Gray Pattern"] = new("contrast", Violet, "plus"),
        ["2D HP Feature Pat Match"] = new("target", Violet, "search"),
        ["2D HP Feature Pattern"] = new("target", Violet, "plus"),
        ["2D Mark Find"] = new("target", Violet, "dot"),
        ["2D Mark Find Pattern"] = new("model", Violet, "dot"),
        ["2D Multi Category Blob Find"] = new("blob", Violet, "multi"),

        // 2D Advanced|Positioning
        ["2D Position Fix"] = new("target", Orange, "star"),

        // 2D Advanced|Recognition
        ["Char Det Cpu"] = new("ocr", Violet, "search"),
        ["Char Rec Cpu"] = new("recognize", Violet, "cpu"),
        ["Code Reader Cpu"] = new("qr", Violet, "cpu"),
        ["Code1D Reader"] = new("barcode", Violet, "star"),
        ["Code2D Reader"] = new("qr", Violet, "star"),
        ["ML Classifier"] = new("classify", Violet),
        ["Ocr"] = new("ocr", Violet),

        // 2D Advanced|Rendering
        ["2D Circle Fit"] = new("fitCircle", Aqua, "star"),
        ["2D Ellipse Fit"] = new("fitEllipse", Aqua, "star"),
        ["2D Line Fit"] = new("fitLine", Aqua, "star"),

        // 2D Advanced|ROI
        ["2D Create ROI"] = new("roi", Orange, "plus"),

        // 2D|Color
        ["Basic 16Gray To 8Gray"] = new("contrast", Pink, "down"),
        ["Basic Channel Extract"] = new("channels", Pink, "out"),
        ["Basic Channel Merge"] = new("channels", Pink, "merge"),
        ["Basic Channel Split"] = new("channels", Pink, "split"),
        ["Basic Color Convert"] = new("color", Pink),

        // 2D|Display
        ["2D Display Data"] = new("monitor", Sky, "bars"),

        // 2D|File
        ["Crop Image"] = new("crop", Orange),
        ["LoadImage"] = new("load", Sky),
        ["Save Render Image"] = new("export", Sky, "check"),
        ["SaveImage"] = new("export", Sky),

        // 2D|Filter
        ["Basic Adaptive Threshold"] = new("threshold", Aqua, "local"),
        ["Basic Arithmetic"] = new("arithmetic", Aqua),
        ["Basic Auto Threshold"] = new("threshold", Aqua, "star"),
        ["Basic Bilateral Filter"] = new("filter", Aqua, "pair"),
        ["Basic Constant Time Clahe"] = new("hist", Aqua, "local"),
        ["Basic Contrast"] = new("contrast", Aqua),
        ["Basic Flip"] = new("flip", Aqua),
        ["Basic Gamma"] = new("curve", Aqua),
        ["Basic Gaussian Filter"] = new("gauss", Aqua),
        ["Basic Histogram Equalize"] = new("hist", Aqua, "equal"),
        ["Basic Histogram Stretch"] = new("hist", Aqua, "expand"),
        ["Basic Laplacian Filter"] = new("edge", Aqua, "L"),
        ["Basic Linear Transform"] = new("linear", Aqua),
        ["Basic Mean Filter"] = new("filter", Aqua, "mean"),
        ["Basic Mean Std Normalize"] = new("bars", Aqua, "equal"),
        ["Basic Median Filter"] = new("filter", Aqua, "mid"),
        ["Basic Morph Close"] = new("dilate", Aqua, "merge"),
        ["Basic Morph Dilate"] = new("dilate", Aqua),
        ["Basic Morph Erode"] = new("erode", Aqua),
        ["Basic Morph Open"] = new("erode", Aqua, "split"),
        ["Basic Polar Revert"] = new("polar", Aqua, "undo"),
        ["Basic Polar Unwrap"] = new("polar", Aqua, "out"),
        ["Basic Prewitt Filter"] = new("edge", Aqua, "P"),
        ["Basic Region Operation"] = new("roi", Aqua, "sum"),
        ["Basic Region Process"] = new("roi", Aqua, "edit"),
        ["Basic Resize"] = new("resize", Aqua),
        ["Basic Roberts Filter"] = new("edge", Aqua, "R"),
        ["Basic Rotate"] = new("rotate", Aqua),
        ["Basic Sauvola Threshold"] = new("threshold", Aqua, "S"),
        ["Basic Sharpen"] = new("sharpen", Aqua),
        ["Basic Sobel Filter"] = new("edge", Aqua, "S"),
        ["Basic Threshold Binarization"] = new("binary", Aqua),
        ["Depth To Gray"] = new("layers", Aqua, "down"),

        // 2D|Geometry
        ["1D Line"] = new("line", Aqua, "dot"),
        ["2D Angle Bisector Detection"] = new("bisect", Aqua),
        ["2D Line Intersection"] = new("intersect", Aqua),
        ["2D Middle Line Search"] = new("pair", Aqua, "mid"),
        ["2D Parallel Line Calculation"] = new("pair", Aqua),
        ["2D Vertical Line Search"] = new("right", Aqua),
        ["Basic Circle Find"] = new("circle", Aqua),
        ["Basic Edge Point Find"] = new("edge", Aqua, "dot"),
        ["Basic Ellipse Find"] = new("ellipse", Aqua),
        ["Basic Line Find"] = new("line", Aqua),

        // 2D|Integrate
        ["2D Sealant"] = new("seal", Mint),

        // 2D|Measure
        ["Basic C2C Measure"] = new("c2c", Mint),
        ["Basic Clarity"] = new("eye", Mint, "bars"),
        ["ES Part Dimensions"] = new("rectangle", Mint, "ruler"),
        ["Basic Edge Width"] = new("edge", Mint, "ruler"),
        ["Basic L2C Measure"] = new("l2c", Mint),
        ["Basic L2E Measure"] = new("l2e", Mint),
        ["Basic L2L Angle"] = new("angle", Mint),
        ["Basic L2L Measure"] = new("gap", Mint),
        ["Basic P2C Measure"] = new("p2c", Mint),
        ["Basic P2E Measure"] = new("p2e", Mint),
        ["Basic P2L Measure"] = new("p2l", Mint),
        ["Basic P2P Measure"] = new("distance", Mint),
        ["Basic P2P Mid"] = new("mid", Mint),
        ["Basic Pixel Statistics"] = new("bars", Mint),
        ["Ring Weld Inspection"] = new("ring", Mint, "check"),

        // 2D|Measurement
        ["Seal 2D Inspection"] = new("seal", Mint, "check"),

        // 2D|Objects
        ["Basic Blob Detect"] = new("blob", Violet),
        ["Basic Shape Match"] = new("match", Violet),
        ["Basic Shape Model"] = new("model", Violet),

        // 2D|Positioning
        ["Basic Position Fix"] = new("target", Orange),

        // 2D|Recognition
        ["Basic 2D Code Reader"] = new("qr", Violet),
        ["Basic Code1D Reader"] = new("barcode", Violet),

        // 2D|Rendering
        ["2D Create Geometry"] = new("geometry", Aqua),
        ["Basic Circle Fit"] = new("fitCircle", Aqua),
        ["Basic Ellipse Fit"] = new("fitEllipse", Aqua),
        ["Basic Line Fit"] = new("fitLine", Aqua),

        // 2D|ROI
        ["Basic Create ROI"] = new("roi", Orange),

        // 2D|Seal Pipeline
        ["Seal 2D ROI"] = new("seal", Mint, "roi"),
        ["Seal 2D RGB"] = new("seal", Mint, "color"),
        ["Seal 2D Inference"] = new("seal", Mint, "play"),
        ["Seal 2D Filter"] = new("seal", Mint, "filter"),
        ["Seal 2D Display"] = new("seal", Mint, "eye"),

        // 3D|Convertion
        ["DepthImageToPointCloud"] = new("cloud", Sky, "in"),
        ["PointCloudToDepthImage"] = new("cloud", Sky, "out"),

        // 3D|Display
        ["3D Display"] = new("cube", Sky, "eye"),
        ["3D Display Data"] = new("cube", Sky, "bars"),

        // 3D|File
        ["LoadPointCloud"] = new("cloud", Sky, "down"),
        ["LoadProfile"] = new("profile", Sky, "down"),
        ["SavePointCloud"] = new("cloud", Sky, "up"),
        ["SaveProfile"] = new("profile", Sky, "up"),
        ["TIFFToPointCloud"] = new("cloud", Sky, "T"),

        // 3D|Filter
        ["3D CloudCompare"] = new("cloud", Sky, "pair"),
        ["3D CutFilter"] = new("cloud", Sky, "crop"),
        ["3D DownSampleFilter"] = new("cloud", Sky, "minus"),
        ["3D GaussianFilter"] = new("gauss", Sky, "dot"),
        ["3D HoleFillingFilter"] = new("cloud", Sky, "plus"),
        ["3D Interpolation"] = new("line", Sky, "plus"),
        ["3D MedianFilter"] = new("cloud", Sky, "mid"),
        ["3D MultiSplicingFilter"] = new("stitch", Sky, "multi"),
        ["3D NormalFilter"] = new("plane", Sky, "up"),
        ["3D OutlierRemovalFilter"] = new("cloud", Sky, "cross"),
        ["3D PercentileFilter"] = new("cloud", Sky, "percent"),
        ["3D PointCloudDeduplication"] = new("cloud", Sky, "merge"),
        ["3D PointCloudOperation"] = new("cloud", Sky, "sum"),
        ["3D PositionAdjustment"] = new("axes", Sky, "pan"),
        ["3D SphereHeightMapping"] = new("sphere", Sky, "up"),
        ["3D SphereUnroll"] = new("sphere", Sky, "out"),
        ["3D SplicingFilter"] = new("stitch", Sky, "dot"),
        ["3D TransformationFilter"] = new("axes", Sky, "swap"),
        ["3D Unroll"] = new("cylinder", Sky, "out"),
        ["SequentialProcessing"] = new("layers", Sky, "play"),
        ["3D XY Height Grid"] = new("grid", Sky, "up"),
        ["3D Level Height Grid"] = new("layers", Sky, "grid"),

        // 3D|Inference
        ["3D Point Cloud Inference"] = new("cloud", Pink, "cube"),

        // 3D|Geometry
        ["3D Boundary"] = new("contour", Aqua),
        ["3D BoundingBox"] = new("cube", Aqua),
        ["3D Circle"] = new("ellipse", Aqua, "dot"),
        ["3D CylinderFitting"] = new("cylinder", Aqua),
        ["3D GeometryCreate"] = new("geometry", Aqua, "plus"),
        ["3D GeometryIntersect"] = new("geometry", Aqua, "cross"),
        ["3D InflectionPoints"] = new("inflect", Aqua),
        ["3D Intersection Line Cloud"] = new("intersect", Aqua, "dot"),
        ["3D PeakFind"] = new("peak", Aqua, "dot"),
        ["3D Plane"] = new("plane", Aqua),
        ["3D PointCloudCentroid"] = new("cloud", Aqua, "target"),
        ["3D RectProbe"] = new("rectangle", Aqua, "search"),
        ["3D Region"] = new("cube", Aqua, "roi"),
        ["3D SphereFitting"] = new("sphere", Aqua),
        ["3D Circular Step"] = new("ring", Aqua, "up"),
        ["3D Circular Aperture"] = new("ring", Aqua, "ruler"),
        ["3D Robust Seed Plane"] = new("plane", Aqua, "check"),

        // 3D|Guidance
        ["3D CalibrationFileSplicing"] = new("grid", Orange, "merge"),
        ["3D CalibrationMatrixComputation"] = new("grid", Orange, "sum"),
        ["3D CoordinateConversion EyeInHand"] = new("robot", Orange, "in"),
        ["3D CoordinateConversion EyeToHand"] = new("robot", Orange, "out"),
        ["3D HandEyeCalibration EyeInHand"] = new("robot", Orange, "target"),
        ["3D HandEyeCalibration EyeToHand"] = new("robot", Orange, "grid"),
        ["3D LineScanCamera Calibration"] = new("laser", Orange, "grid"),

        // 3D|Integrate
        ["3D ProfileSealant"] = new("profile", Mint, "seal"),
        ["3D Sealant"] = new("seal", Mint, "cube"),
        ["3D Solder Joint"] = new("joint", Mint),
        ["3D TrajectorySealant"] = new("seal", Mint, "out"),
        ["PinMatch"] = new("pin", Mint, "search"),
        ["PinRecipe"] = new("pin", Mint, "edit"),

        // 3D|Measurement
        ["3D Angle"] = new("angle", Mint, "cube"),
        ["3D Distance"] = new("distance", Mint, "cube"),
        ["3D Flatness"] = new("flat", Mint),
        ["3D Gap"] = new("gap", Mint, "cube"),
        ["3D Height"] = new("height", Mint),
        ["3D ParallelismPlaneLine"] = new("plane", Mint, "line"),
        ["3D ParallelismPlanePlane"] = new("planes", Mint),
        ["3D PerpendicularityPlaneLine"] = new("plane", Mint, "right"),
        ["3D PerpendicularityPlanePlane"] = new("planes", Mint, "right"),
        ["3D PointPosition"] = new("axes", Mint, "dot"),
        ["3D ProfileofLine"] = new("profile", Mint),
        ["3D ProfileofLineLine"] = new("profile", Mint, "pair"),
        ["3D ProfileofSurfaceCamberedSurface"] = new("surface", Mint, "curve"),
        ["3D ProfileofSurfacePlane"] = new("surface", Mint, "line"),
        ["3D SurfaceArea"] = new("surface", Mint),
        ["3D Volume"] = new("cube", Mint, "sum"),
        ["Coplanarity"] = new("planes", Mint, "equal"),
        ["RegressPlaneCoplanarity"] = new("plane", Mint, "equal"),
        ["SeatSurfaceCoplanarity"] = new("flat", Mint, "dot"),
        ["Ring Weld 3D Inspection"] = new("ring", Mint, "cube"),
        ["Seal 3D Inspection"] = new("sealDepth", Mint, "check"),
        ["Seal Joint Inspection"] = new("joint", Mint, "check"),

        // 3D|Objects
        ["3D Blob"] = new("blob", Violet, "cube"),
        ["3D Defect"] = new("defect", Violet),
        ["3D Matching"] = new("match", Violet, "cube"),
        ["3D ModelTraining"] = new("model", Violet, "cube"),

        // 3D|Positioning
        ["3D RightAnglePositioning"] = new("right", Orange, "target"),
        ["3D RoundHolePositioning"] = new("circle", Orange, "target"),
        ["Multilateration"] = new("points", Orange, "target"),

        // 3D|Profile
        ["3D ProfileArbitraryCapture"] = new("profile", Sky, "edit"),
        ["3D ProfileArea"] = new("profile", Sky, "sum"),
        ["3D ProfileCapture"] = new("profile", Sky, "crop"),
        ["3D ProfileCircle"] = new("profile", Sky, "circle"),
        ["3D ProfileCrossSectionStep"] = new("stepHeight", Sky),
        ["3D ProfileDistance"] = new("profile", Sky, "ruler"),
        ["3D ProfileInflectionPoints"] = new("inflect", Sky, "dot"),
        ["3D ProfileIntersection"] = new("profile", Sky, "cross"),
        ["3D ProfileLine"] = new("profile", Sky, "line"),
        ["Profile Display Data"] = new("profile", Sky, "eye"),
        ["ProfileCreateROI"] = new("profile", Sky, "roi"),

        // 3D|ROI
        ["CreateROI"] = new("cube", Orange, "plus"),
        ["CreateROIArray"] = new("roi", Orange, "grid"),
        ["MergeROI"] = new("roi", Orange, "merge"),
        ["3D Radial Sampling Region"] = new("polar", Orange, "roi"),
        ["3D Connected Plane Region"] = new("plane", Orange, "roi"),

        // 3D|Seal Pipeline
        ["Seal Find Center 3D"] = new("seal", Mint, "target"),
        ["Seal Face Regions"] = new("seal", Mint, "multi"),
        ["Seal Face Height"] = new("seal", Mint, "up"),
        ["Seal Directional Height"] = new("seal", Mint, "pan"),
        ["Seal Locate 3D"] = new("seal", Mint, "search"),
        ["Seal Sample Parameters"] = new("sliders", Mint, "seal"),
        ["Seal 3D ROI"] = new("sealDepth", Mint, "roi"),
        ["Seal 3D Prepare"] = new("seal", Mint, "edit"),
        ["Seal 3D Measure"] = new("seal", Mint, "ruler"),
        ["Seal 3D Display"] = new("sealDepth", Mint, "eye"),
        ["Seal Joint Evidence"] = new("joint", Mint, "eye"),

        // AI Engine
        ["AIDI Engine"] = new("chip", Pink, "A"),
        ["AIDI3 Engine"] = new("chip", Pink, "3"),
        ["TYDI AI Engine"] = new("chip", Pink, "T"),

        // AI|缺陷分割
        ["ONNX Segmentation"] = new("segment", Pink),

        // AI|AIDI
        ["AIDI Infer"] = new("brain", Pink, "play"),
        ["AIDI3 Infer"] = new("brain", Pink, "3"),

        // AI|HALCON
        ["HALCON DL Inference"] = new("brain", Pink, "H"),

        // AI|TYDI AI
        ["TYDI AI Ad Infer"] = new("defect", Pink, "search"),
        ["TYDI AI Cls Infer"] = new("classify", Pink, "play"),
        ["TYDI AI Det Infer"] = new("target", Pink, "play"),
        ["TYDI AI Ins Seg Infer"] = new("segment", Pink, "multi"),
        ["TYDI AI Ocr Infer"] = new("ocr", Pink, "play"),
        ["TYDI AI Rot Infer"] = new("rotate", Pink, "play"),
        ["TYDI AI Seg Infer"] = new("segment", Pink, "play"),

        // Capture
        ["Capture"] = new("camera", Sky),
        ["Do3Think Control"] = new("sliders", Sky, "D"),
        ["GCI GC3D Capture"] = new("camera", Sky, "G"),
        ["Gocator Capture"] = new("camera", Sky, "O"),
        ["Gocator GoPxL Capture"] = new("camera", Sky, "P"),
        ["Gocator GoPxL Control"] = new("sliders", Sky, "P"),
        ["GocatorControl"] = new("sliders", Sky, "O"),
        ["Hypersen HPS-DBL Capture"] = new("camera", Sky, "H"),
        ["Hypersen HPS-DBL Control"] = new("sliders", Sky, "H"),
        ["Lvm Capture"] = new("camera", Sky, "L"),
        ["LvmControl"] = new("sliders", Sky, "L"),
        ["MegaPhase SizectorS Capture"] = new("camera", Sky, "S"),
        ["Mv3d Capture"] = new("camera", Sky, "M"),
        ["Percipio Capture"] = new("camera", Sky, "C"),
        ["Phoskey Capture"] = new("camera", Sky, "F"),
        ["Phoskey Control"] = new("sliders", Sky, "F"),
        ["Thinkfocus Capture"] = new("camera", Sky, "T"),
        ["Thinkfocus Control"] = new("sliders", Sky, "T"),

        // Communication
        ["SerialPort"] = new("serial", Aqua),
        ["TcpClient"] = new("monitor", Aqua, "in"),
        ["TcpServer"] = new("server", Aqua),
        ["Udp"] = new("network", Aqua, "out"),

        // Communication|ASCII
        ["ReciveString"] = new("bubble", Aqua, "in"),
        ["SendString"] = new("bubble", Aqua, "out"),

        // Communication|I/O
        ["Read I/O"] = new("signal", Aqua, "in"),
        ["Wait I/O"] = new("signal", Aqua, "clock"),
        ["Write I/O"] = new("signal", Aqua, "out"),

        // Communication|Modbus
        ["ModbusReadBit"] = new("signal", Aqua, "down"),
        ["ModbusReadRegister"] = new("server", Aqua, "down"),
        ["ModbusWriteBit"] = new("signal", Aqua, "up"),
        ["ModbusWriteRegister"] = new("server", Aqua, "up"),

        // Communication|PLC
        ["ReadPlc"] = new("plc", Aqua, "in"),
        ["WritePlc"] = new("plc", Aqua, "out"),

        // ES|Device
        ["ES Device Acquire"] = new("camera", Sky, "down"),
        ["ES Sszn Parameter"] = new("laser", Sky, "edit"),
        ["ES Multi Shot Trigger"] = new("burst", Sky),
        ["ES Frame Check"] = new("camera", Mint, "target"),
        ["ES Presence Check"] = new("target", Mint, "check"),
        ["ES Shot Policy"] = new("sliders", Sky, "multi"),
        ["ES Shot Check"] = new("checklist", Sky, "search"),
        ["ES Shot Summary"] = new("bars", Sky, "check"),
        ["ES Serial Light"] = new("light", Sky),
        ["ES Device Exchange"] = new("plug", Sky, "swap"),

        // File
        ["Create Table"] = new("table", Sky, "plus"),
        ["Read Recipe File"] = new("book", Sky, "down"),
        ["Save IM Screenshot"] = new("camera", Sky, "check"),
        ["Write CSV"] = new("table", Sky, "out"),
        ["Write Log"] = new("list", Sky, "edit"),
        ["Write Table"] = new("table", Sky, "edit"),
        ["Production Archive"] = new("archive", Sky),

        // hidden
        ["Break"] = new("loop", Gold, "cross"),
        ["Continue"] = new("loop", Gold, "play"),
        ["Else"] = new("branch", Gold, "out"),
        ["End Group"] = new("folder", Gold, "end"),
        ["End If"] = new("merge", Gold),
        ["End Loop"] = new("endloop", Gold),
        ["Group"] = new("folder", Gold),
        ["MultiHeight"] = new("layers", Gold, "up"),

        // I/O
        ["AdLink Dask"] = new("signal", Aqua, "A"),
        ["IOEmulator"] = new("signal", Aqua, "play"),
        ["Tydi IO"] = new("signal", Aqua, "T"),

        // Logic
        ["Call"] = new("call", Gold),
        ["Delay"] = new("timer", Gold),
        ["If"] = new("branch", Gold),
        ["Info Popup"] = new("bubble", Gold),
        ["Jump"] = new("jump", Gold),
        ["Loop"] = new("loop", Gold),
        ["Mark"] = new("flag", Gold),
        ["Parallel Call"] = new("parallel", Gold),
        ["SwitchRecipe"] = new("book", Gold, "swap"),
        ["Value Check"] = new("test", Gold),

        // Modbus
        ["ModbusRtuMaster"] = new("serial", Aqua, "up"),
        ["ModbusRtuSlave"] = new("serial", Aqua, "down"),
        ["ModbusTcpClient"] = new("network", Aqua, "in"),
        ["ModbusTcpServer"] = new("server", Aqua, "swap"),

        // PLC
        ["Hilscher cifX"] = new("plc", Aqua, "H"),
        ["Inovance Easy Tcp"] = new("plc", Aqua, "E"),
        ["Inovance Tcp"] = new("plc", Aqua, "I"),
        ["KeyenceNanoSerialOverTcp"] = new("plc", Aqua, "K"),
        ["MelsecA1EBinaryTCP"] = new("plc", Aqua, "B"),
        ["MelsecMcAsciiTCP"] = new("plc", Aqua, "A"),
        ["OmronCipTcp"] = new("plc", Aqua, "C"),
        ["OmronFinsTcp"] = new("plc", Aqua, "F"),
        ["OmronFinsUdp"] = new("plc", Aqua, "U"),
        ["Siemens S7"] = new("plc", Aqua, "S"),

        // Script
        ["Lua"] = new("code", Pink),
        ["CSharp"] = new("sharp", Pink),

        // Sensor
        ["Benano"] = new("laser", Sky, "B"),
        ["Do3Think"] = new("sensor", Sky, "D"),
        ["FocalSpec"] = new("laser", Sky, "F"),
        ["GCI GC3D"] = new("laser", Sky, "G"),
        ["GigE Camera"] = new("sensor", Sky, "network"),
        ["Gocator"] = new("laser", Sky, "O"),
        ["Gocator GoPxL"] = new("laser", Sky, "P"),
        ["Hypersen HPS-DBL"] = new("laser", Sky, "D"),
        ["Hypersen HPS-LCF"] = new("laser", Sky, "H"),
        ["Keyence LJ-S8000"] = new("laser", Sky, "S"),
        ["Keyence LJ-V7000"] = new("laser", Sky, "V"),
        ["Keyence LJ-X8000"] = new("laser", Sky, "X"),
        ["Lvm"] = new("laser", Sky, "L"),
        ["MegaPhase Hdc"] = new("sensor", Sky, "3"),
        ["MegaPhase Sizector"] = new("sensor", Sky, "Q"),
        ["MegaPhase SizectorS"] = new("sensor", Sky, "S"),
        ["Mv3d"] = new("sensor", Sky, "M"),
        ["Mv3d RGB-D"] = new("sensor", Sky, "color"),
        ["Oi GTCamera"] = new("sensor", Sky, "I"),
        ["Percipio"] = new("sensor", Sky, "C"),
        ["Phoskey GL"] = new("sensor", Sky, "F"),
        ["RVBUST RVC"] = new("sensor", Sky, "R"),
        ["SSZN SR7"] = new("laser", Sky, "7"),
        ["Sick Ranger3/Rular3000 Series"] = new("laser", Sky, "R"),
        ["SmartRay"] = new("laser", Sky, "T"),
        ["Thinkfocus"] = new("sensor", Sky, "T"),
        ["Thinkfocus Controller"] = new("plc", Sky, "T"),
        ["Usb Camera"] = new("sensor", Sky, "plug"),
        ["ZTVTech"] = new("sensor", Sky, "Z"),
        ["iRAYPLE DL"] = new("laser", Sky, "I"),
        ["wenglor weCat3D"] = new("laser", Sky, "W"),

        // Variable
        ["Create Array"] = new("array", Violet, "plus"),
        ["Create Text"] = new("text", Violet, "plus"),
        ["LiteralText"] = new("text", Violet),
        ["String Concat"] = new("text", Violet, "merge"),
        ["String Split"] = new("text", Violet, "split"),
        ["Value Setting"] = new("variable", Violet),
    };
}
