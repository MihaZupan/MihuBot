#nullable enable

namespace MihuBot.Molly.Attestation;

/// <summary>
/// The Molly app builds allowed to enroll, kept in <see cref="MollyKeyStore"/>. Empty allows any well-formed app identity.
/// </summary>
public sealed class MollyAttestationApps(IReadOnlyList<MollyAttestationApp> apps)
{
    public IReadOnlyList<MollyAttestationApp> Apps { get; } = apps;

    /// <summary>
    /// <c>package:sha256hex</c> entries. The digest is SHA-256 of the app's signing certificate, as reported in
    /// <c>AttestationApplicationId</c>. Hex may be colon-separated.
    /// </summary>
    /// <exception cref="FormatException">An entry is malformed.</exception>
    public static MollyAttestationApps Parse(IEnumerable<string>? entries)
    {
        if (entries is null)
        {
            return new MollyAttestationApps([]);
        }

        return new MollyAttestationApps([.. entries.Select(entry =>
        {
            int separator = entry.IndexOf(':', StringComparison.Ordinal);

            if (separator <= 0)
            {
                throw new FormatException("Molly attestation app entries must be 'package:sha256hex'.");
            }

            string packageName = entry.Substring(0, separator).Trim();
            byte[] digest = Convert.FromHexString(entry.Substring(separator + 1).Replace(":", "", StringComparison.Ordinal).Trim());

            if (!MollyAttestationVerifier.IsValidPackageName(packageName))
            {
                throw new FormatException($"Molly attestation apps contain an invalid package name '{packageName}'.");
            }

            if (digest.Length != 32)
            {
                throw new FormatException("Molly attestation app digests must be SHA-256.");
            }

            return new MollyAttestationApp(packageName, digest);
        })]);
    }
}
