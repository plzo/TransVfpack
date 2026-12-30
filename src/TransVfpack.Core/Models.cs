namespace TransVfpack.Core;

[Flags]
public enum LabelFormats { AqLabel = 1, LabelMe = 2 }

public enum MultiPageExportMode { Preserve = 0, Split = 1 }

public sealed record ConversionOptions(IReadOnlyList<string> InputFiles, string OutputDirectory,
    LabelFormats Formats = LabelFormats.AqLabel | LabelFormats.LabelMe,
    MultiPageExportMode MultiPageMode = MultiPageExportMode.Preserve);

public sealed record ConversionProgress(int Completed, int Total, string Message);
public sealed record ConversionIssue(string Package, uint? SampleId, string Message);
public sealed record ConvertedImage(string Path, IReadOnlyList<int> SourcePages, string Sha256);
public sealed record ConvertedSample(string Package, uint SampleId, string OriginalPath,
    string ImagePath, IReadOnlyList<string> LabelPaths, int Regions, int Pages, string Sha256)
{
    // Keep ImagePath/Sha256 for existing report consumers; Images covers every output.
    public IReadOnlyList<ConvertedImage> Images { get; init; } = [];
}
public sealed record PageContext(int? PageNumber, int SourcePageCount);

public sealed class ConversionResult
{
    public string OutputDirectory { get; set; } = "";
    public int TotalSamples { get; set; }
    public int ConvertedSamples => Samples.Count;
    public bool Cancelled { get; set; }
    public bool Success => !Cancelled && Errors.Count == 0 && ConvertedSamples == TotalSamples;
    public List<ConvertedSample> Samples { get; } = [];
    public List<ConversionIssue> Errors { get; } = [];
    public List<ConversionIssue> Warnings { get; } = [];
}

public sealed record Vertex(float X, float Y);
public sealed record LabelRegion(string Id, IReadOnlyList<Vertex> Outer,
    IReadOnlyList<IReadOnlyList<Vertex>> Holes, float Angle, string Name, float Score,
    IReadOnlyDictionary<string, string> ExtraFields, string Column = "");
public sealed record LabelColumn(string Name, string Type, IReadOnlyList<LabelRegion> Regions, bool Present = true);
public sealed record ImageMetadata(string FilePath, float Width, float Height,
    IReadOnlyList<uint> Channels, IReadOnlyList<int> Depths, string Fingerprint,
    bool FromCamera, IReadOnlyList<string> Tags);
