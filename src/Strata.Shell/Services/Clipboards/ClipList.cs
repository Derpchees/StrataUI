using System.Windows.Media.Imaging;

namespace Strata.Shell.Services.Clipboards;

/// <summary>Algo que se copió: un texto, una imagen o archivos.</summary>
public sealed class ClipItem
{
    public string? Text { get; init; }
    public BitmapSource? Image { get; init; }
    /// <summary>Para reconocer la misma imagen copiada otra vez.</summary>
    public string? ImageHash { get; init; }
    public IReadOnlyList<string>? Files { get; init; }
    public DateTime Time { get; set; } = DateTime.Now;
    public bool Pinned { get; set; }

    public bool SameAs(ClipItem other) =>
        Text != null ? Text == other.Text
        : Files != null ? other.Files != null && Files.SequenceEqual(other.Files, StringComparer.OrdinalIgnoreCase)
        : ImageHash != null && ImageHash == other.ImageHash;

    public bool Matches(string query) =>
        query.Length == 0 || Text?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true
        || Files?.Any(f => f.Contains(query, StringComparison.CurrentCultureIgnoreCase)) == true;
}

/// <summary>Lo copiado, de lo más nuevo a lo más viejo. Lo fijado no se borra al llenarse.</summary>
public sealed class ClipList
{
    public const int MaxItems = 50, MaxImages = 8;

    private readonly List<ClipItem> _items = [];

    public IReadOnlyList<ClipItem> Items => _items;

    /// <summary>Lo agrega arriba; si ya estaba, sube y sigue fijado.</summary>
    public void Add(ClipItem item)
    {
        int index = _items.FindIndex(i => i.SameAs(item));
        if (index >= 0)
        {
            item.Pinned |= _items[index].Pinned;
            _items.RemoveAt(index);
        }
        _items.Insert(0, item);
        Trim(_items.Where(i => !i.Pinned && i.Image != null), MaxImages);
        Trim(_items.Where(i => !i.Pinned), MaxItems);
    }

    private void Trim(IEnumerable<ClipItem> kind, int max)
    {
        foreach (var old in kind.Skip(max).ToList())
            _items.Remove(old);
    }

    public void Remove(ClipItem item) => _items.Remove(item);

    /// <summary>Borra todo menos lo fijado.</summary>
    public void Clear() => _items.RemoveAll(i => !i.Pinned);

    /// <summary>Lo que se ve: lo fijado arriba, y lo que tenga el texto buscado.</summary>
    public List<ClipItem> Shown(string query) =>
        _items.Where(i => i.Matches(query.Trim())).OrderByDescending(i => i.Pinned).ToList();
}
