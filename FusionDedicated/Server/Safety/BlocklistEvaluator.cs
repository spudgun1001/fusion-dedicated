namespace FusionDedicated.Server.Safety;

public sealed record BlockVerdict(bool Blocked, string Layer, string Reason)
{
    public static readonly BlockVerdict Allowed = new(false, "", "");
}

/// <summary>
/// Decides whether a barcode may be spawned.
///
/// The owner's whitelist wins over every list, their own and Fusion's community
/// one. It used to stop short of the community list, on the grounds that it
/// covers mods that are malicious rather than merely unwanted, which left an
/// operator with one refused gun no lever but turning that whole list off. A
/// barcode written into a file by hand is a deliberate act, and a narrower one
/// than disabling the protection for everything else.
/// </summary>
public sealed class BlocklistEvaluator
{
    private readonly IReadOnlySet<string> _operatorBarcodes;
    private readonly GlobalModBlacklist? _global;
    private readonly IReadOnlyDictionary<string, int> _catalogue;
    private readonly BlocklistFile? _file;
    private readonly bool _extended;
    private readonly bool _allowExplosions;

    public BlocklistEvaluator(
        IReadOnlySet<string> operatorBarcodes,
        GlobalModBlacklist? global = null,
        IReadOnlyDictionary<string, int>? catalogue = null,
        BlocklistFile? file = null,
        bool extendedProtection = false,
        bool allowExplosions = false)
    {
        _operatorBarcodes = operatorBarcodes;
        _global = global;
        _catalogue = catalogue ?? new Dictionary<string, int>();
        _file = file?.Enabled == true ? file : null;
        _extended = extendedProtection;
        _allowExplosions = allowExplosions;
    }

    public BlockVerdict Check(string barcode, PermissionLevel senderRank = PermissionLevel.Default)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return BlockVerdict.Allowed;
        }

        bool whitelisted = _file?.Whitelist.Contains(barcode, StringComparer.Ordinal) == true;

        if (!whitelisted && _extended)
        {
            if (BuiltInSafety.Barcodes.Contains(barcode))
            {
                return new BlockVerdict(true, "built-in", "on the built-in AntiNuke list");
            }

            foreach (string keyword in BuiltInSafety.Keywords)
            {
                if (_allowExplosions && keyword == BuiltInSafety.ExplosionKeyword)
                {
                    continue;
                }

                if (barcode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return new BlockVerdict(true, "built-in", $"barcode contains '{keyword}'");
                }
            }
        }

        if (!whitelisted && _file != null)
        {
            if (_file.Barcodes.Contains(barcode, StringComparer.Ordinal))
            {
                return new BlockVerdict(true, "blocklist", "on this server's blocklist");
            }

            foreach (string keyword in _file.Keywords)
            {
                if (!string.IsNullOrWhiteSpace(keyword)
                    && barcode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return new BlockVerdict(true, "keyword", $"barcode contains '{keyword}'");
                }
            }
        }

        // The whitelist covers this too.
        //
        // It did not, so a mod on Fusion's global list could not be allowed here
        // at all: an operator's only lever was turning the whole global list off.
        // The lists are advice to a server owner, and the owner naming a barcode
        // is a more specific answer than a list they did not write.
        if (!whitelisted && _global != null && MatchesGlobal(barcode, out string reason))
        {
            return new BlockVerdict(true, "global", reason);
        }

        if (!whitelisted && _operatorBarcodes.Contains(barcode))
        {
            return new BlockVerdict(true, "operator", "on this server's blacklist");
        }

        if (_file != null
            && _file.OperatorOnly.Contains(barcode, StringComparer.Ordinal)
            && !senderRank.IsAtLeast(PermissionLevel.Operator))
        {
            return new BlockVerdict(true, "operator-only", "only operators may spawn this");
        }

        return BlockVerdict.Allowed;
    }

    /// <summary>
    /// A barcode's first segment is the name id Fusion's list uses. Mod id matching
    /// needs the catalogue, since a spawn request carries no mod id.
    /// </summary>
    private bool MatchesGlobal(string barcode, out string reason)
    {
        string nameId = barcode.Split('.', 2)[0];
        _catalogue.TryGetValue(barcode, out int modId);

        foreach (var mod in _global!.Mods)
        {
            if (mod.Barcodes.Contains(barcode, StringComparer.Ordinal))
            {
                reason = $"barcode listed under '{mod.NameId}'";
                return true;
            }

            if (!string.IsNullOrEmpty(mod.NameId)
                && string.Equals(mod.NameId, nameId, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"mod '{mod.NameId}' is blacklisted";
                return true;
            }

            if (mod.ModId > 0 && modId == mod.ModId)
            {
                reason = $"mod.io id {mod.ModId} is blacklisted";
                return true;
            }
        }

        reason = "";
        return false;
    }
}
