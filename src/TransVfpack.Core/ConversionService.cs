namespace TransVfpack.Core;

public sealed partial class ConversionService
{
    public Task<ConversionResult> ConvertAsync(ConversionOptions options,
        IProgress<ConversionProgress>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Convert(options, progress, cancellationToken), CancellationToken.None);
}
