namespace Service.Contracts;

public interface IVideoStager
{
    /// <summary>
    /// Moves a validated local upload into final storage and stages its JPEG poster.
    /// On failure the caller retains ownership of the temporary input.
    /// </summary>
    Task<IStagedImage> StageAsync(string temporaryPath, CancellationToken cancellationToken = default);
}
