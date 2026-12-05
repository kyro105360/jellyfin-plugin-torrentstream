namespace Jellyfin.Plugin.ImportedVersionPriority;

public interface IVideoVersionMerger
{
    Task MergeAsync(Guid[] ids, CancellationToken cancellationToken);
}
