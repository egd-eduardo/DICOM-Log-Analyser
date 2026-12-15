using DicomLogAnalyser.Core.Indexing;

namespace DicomLogAnalyser.Core.Transfer;

/// <summary>
/// The capacity of the network link each gateway uploads through (for example the site's MPLS line), per source and
/// gateway folder (<c>Gateway/Litoral</c>; empty for files directly in the source folder). Gateways without a setting are
/// assumed to have <see cref="DefaultMbps"/>.
/// </summary>
public sealed class UploadLinks(IndexDatabase db)
{
    public const int DefaultMbps = 100;
    public const int MaxMbps = 100_000;

    public IReadOnlyDictionary<(long SourceId, string Folder), int> All()
    {
        var result = new Dictionary<(long, string), int>();
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT source_id, folder, mbps FROM upload_links";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[(r.GetInt64(0), r.GetString(1))] = r.GetInt32(2);
        return result;
    }

    /// <summary>Saves a gateway's link capacity, or removes it (back to the default) when <paramref name="mbps"/> is null.</summary>
    public void Set(long sourceId, string folder, int? mbps)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (mbps is < 1 or > MaxMbps) throw new ArgumentOutOfRangeException(nameof(mbps));
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        if (mbps is null)
        {
            cmd.CommandText = "DELETE FROM upload_links WHERE source_id=$s AND folder=$f";
        }
        else
        {
            cmd.CommandText = "INSERT INTO upload_links (source_id, folder, mbps) VALUES ($s, $f, $m) ON CONFLICT (source_id, folder) DO UPDATE SET mbps=excluded.mbps";
            cmd.Parameters.AddWithValue("$m", mbps.Value);
        }

        cmd.Parameters.AddWithValue("$s", sourceId);
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.ExecuteNonQuery();
        db.MarkChanged();
    }
}
