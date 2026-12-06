namespace Launcher.Infrastructure.Updates;

// Build identity, never a capability marker supplied by the feed, environment or adjacent files.
// The icon-normalized binary is pinned; changing native source/toolchain requires a new review.
internal static class StrictUpdaterIdentity
{
    internal const string SourceCommit = "92d6a1c91716729d449034df5c50307dcce39493";
    internal const string Sha256 = "FB62668CB184757082A15844205509695ED7AD5F7A79426040D333A8ECFD3642";
    internal const long Length = 5342720;
}
