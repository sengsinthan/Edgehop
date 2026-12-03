namespace Edgehop.Update;

/// <summary>
/// The public half of the key that signs each release's SHA256SUMS.txt (dev-plan.md, Phase 8).
/// Written by <c>dotnet run --file installer\update-signing.cs -- new-key</c>; the private half
/// stays outside the repository. While it is null, one-click install is off and only the download
/// page is offered.
/// </summary>
internal static class UpdateKey
{
    /// <summary>ECDSA P-256 SubjectPublicKeyInfo, Base64.</summary>
    public static readonly string? PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEhhKrz3dHuXnwQhUDKUEEB91aoiBdZN2P+KTHh9VhWcvHTRZPw08sOgVGn0LsTVsdp7jdkBIIDiTwpKF/Nhikcg==";
}
