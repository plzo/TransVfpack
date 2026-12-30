namespace TransVfpack.Core;

/// <summary>A source/label dataset folder converted to LabelMe in a new output directory.</summary>
public sealed record DatasetConversionOptions(string InputDirectory, string OutputDirectory);
