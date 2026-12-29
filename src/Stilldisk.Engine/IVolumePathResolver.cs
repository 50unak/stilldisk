namespace Stilldisk.Engine;

/// <summary>
/// Resolves local filesystem paths to their underlying Windows volume GUID identity.
/// </summary>
public interface IVolumePathResolver
{
    /// <summary>
    /// Resolves the normalized <c>\\?\Volume{GUID}\</c> path for the actual volume holding
    /// <paramref name="path"/>, following directory junctions, symlinks, SUBST drives, and
    /// volume mount points. When <paramref name="path"/> does not exist yet, walks up to the
    /// nearest existing ancestor directory. Throws when the volume cannot be resolved.
    /// </summary>
    string ResolveVolumeGuidPath(string path);
}
