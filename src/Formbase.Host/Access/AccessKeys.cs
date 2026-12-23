using System.Security.Cryptography;
using System.Text;
using Formbase.Host.Composition;

namespace Formbase.Host.Access;

/// <summary>
/// The keys a caller may present to reach this host, read once from <c>Formbase:Access:Keys</c>.
/// <para>
/// A host is a service, not a directory of people: a key says which <em>service</em> may call, never
/// who a person is or what they may see, so it assumes nothing about what the host is used for.
/// None configured, the host answers everyone who can reach it — as it always has — and says so when
/// it starts. More than one may be configured so a key can be rotated without a moment in which the
/// old one is refused and the new one not yet deployed.
/// </para>
/// <para>
/// Erasing a document's content cannot be undone, so an access key does not allow it: the keys under
/// <c>Formbase:Access:EraseKeys</c> do, and none is configured unless somebody does. Such a key is an access key as well.
/// </para>
/// </summary>
internal sealed class AccessKeys
{
    /// <summary>
    /// The shortest key accepted. A key a person could type from memory is one an attacker can guess;
    /// 32 characters is what a generated key of 128 bits or more always reaches in hex or base64.
    /// </summary>
    internal const int MinimumLength = 32;

    private const string Scheme = "Bearer ";

    private readonly byte[][] _digests;
    private readonly byte[][] _erasing;

    private AccessKeys(byte[][] digests, byte[][] erasing)
    {
        _digests = digests;
        _erasing = erasing;
    }

    /// <summary>Whether a key is required at all — false when none is configured.</summary>
    public bool Required => _digests.Length > 0;

    /// <exception cref="HostConfigurationException">A configured key is shorter than <see cref="MinimumLength"/>.</exception>
    public static AccessKeys From(IConfiguration configuration)
    {
        return new AccessKeys(Digests(configuration, "Formbase:Access:Keys"), Digests(configuration, "Formbase:Access:EraseKeys"));
    }

    private static byte[][] Digests(IConfiguration configuration, string section)
    {
        var keys = configuration.GetSection(section).GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrEmpty(value))
            .Select(value => value!)
            .ToArray();

        if (keys.Any(key => key.Length < MinimumLength))
        {
            // The key itself is not echoed: the message is written to a log.
            throw new HostConfigurationException(
                $"{section} holds a key shorter than {MinimumLength} characters; generate a longer one.");
        }

        return keys.Select(Digest).ToArray();
    }

    /// <summary>
    /// Whether <paramref name="request"/> presents one of the keys, an erasing one included. Compared as fixed-length digests in
    /// constant time, so neither the length nor the first differing character of a key can be learned
    /// from how long a refusal takes.
    /// </summary>
    public bool Accepts(HttpRequest request) => Presents(request, _digests) | Presents(request, _erasing);

    /// <summary>Whether <paramref name="request"/> presents a key that may erase. On a host that asks for no access key, too: nobody may unless a key says so.</summary>
    public bool MayErase(HttpRequest request) => Presents(request, _erasing);

    private static bool Presents(HttpRequest request, byte[][] keys)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var digest = Digest(header[Scheme.Length..].Trim());
        var accepted = false;
        foreach (var key in keys)
        {
            accepted |= CryptographicOperations.FixedTimeEquals(digest, key);
        }

        return accepted;
    }

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}
