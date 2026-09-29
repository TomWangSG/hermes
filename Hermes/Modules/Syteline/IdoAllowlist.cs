using Microsoft.Extensions.Options;

namespace Hermes.Modules.Syteline;

public interface IIdoAllowlist
{
    bool IsAllowed(string idoName);

    /// <summary>Throws <see cref="IdoNotAllowedException"/> when the IDO is not permitted.</summary>
    void EnsureAllowed(string idoName);
}

public sealed class IdoNotAllowedException(string idoName)
    : InvalidOperationException(
        $"IDO '{idoName}' is not on the Hermes allowlist. Hermes reads only the IDOs it " +
        $"needs; add it to Syteline:Idos in configuration if that has genuinely changed.")
{
    public string IdoName { get; } = idoName;
}

/// <summary>
/// Restricts Hermes to the three IDOs it needs. The whole ERP is reachable through this
/// service, so pinning the surface shut costs nothing and removes a class of mistake.
/// </summary>
public sealed class IdoAllowlist : IIdoAllowlist
{
    private readonly HashSet<string> _allowed;

    public IdoAllowlist(IOptions<SytelineOptions> options)
    {
        _allowed = new HashSet<string>(options.Value.Idos.All(), StringComparer.OrdinalIgnoreCase);
    }

    public bool IsAllowed(string idoName) => _allowed.Contains(idoName);

    public void EnsureAllowed(string idoName)
    {
        if (!IsAllowed(idoName))
        {
            throw new IdoNotAllowedException(idoName);
        }
    }
}
