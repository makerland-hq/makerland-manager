using System.Net;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.App.ViewModels;

public enum VmColumn
{
    Name,
    State,
    Host,
    Size,
    IPv4,
    Identity,
    Provisioning,
}

/// <summary>A column of the VM table and whether the table is sorted by it.</summary>
public sealed class ColumnHeader(VmColumn column) : ViewModelBase
{
    private bool isActive;
    private bool descending;

    public VmColumn Column => column;

    public bool IsActive => isActive;

    /// <summary>The table is sorted by this column, A to Z.</summary>
    public bool Ascending => isActive && !descending;

    /// <summary>The table is sorted by this column, Z to A.</summary>
    public bool Descending => isActive && descending;

    internal void Show(VmSort sort)
    {
        (isActive, descending) = (sort.Column == column, sort.Descending);
        foreach (var property in (string[])[nameof(IsActive), nameof(Ascending), nameof(Descending)])
        {
            OnPropertyChanged(property);
        }
    }
}

/// <summary>One header per column, by name, for the table's header row to bind to.</summary>
public sealed class ColumnHeaders
{
    public ColumnHeader Name { get; } = new(VmColumn.Name);
    public ColumnHeader State { get; } = new(VmColumn.State);
    public ColumnHeader Host { get; } = new(VmColumn.Host);
    public ColumnHeader Size { get; } = new(VmColumn.Size);
    public ColumnHeader IPv4 { get; } = new(VmColumn.IPv4);
    public ColumnHeader Identity { get; } = new(VmColumn.Identity);
    public ColumnHeader Provisioning { get; } = new(VmColumn.Provisioning);

    public IEnumerable<ColumnHeader> All => [Name, State, Host, Size, IPv4, Identity, Provisioning];

    internal void Show(VmSort sort)
    {
        foreach (var header in All)
        {
            header.Show(sort);
        }
    }
}

/// <summary>
/// How the VM table is ordered. Rows with nothing in the sorted column go last either way, and ties fall back to the
/// VM's name.
/// </summary>
public sealed record VmSort(VmColumn Column = VmColumn.Name, bool Descending = false) : IComparer<VmSummary>
{
    private static readonly NaturalComparer Natural = new();

    /// <summary>Sorts by <paramref name="column"/>, turning the order round if it's already sorted by it.</summary>
    public VmSort By(VmColumn column) => column == Column ? this with { Descending = !Descending } : new VmSort(column);

    public int Compare(VmSummary? x, VmSummary? y)
    {
        if (x is null || y is null)
        {
            return (x is null).CompareTo(y is null);
        }

        var order = Column switch
        {
            VmColumn.State => Keyed(x, y, v => StateRank(v.State)),
            VmColumn.Host => Keyed(x, y, v => v.Host, Natural),
            VmColumn.Size => Keyed(x, y, v => (v.MemoryBytes, v.ProcessorCount)),
            VmColumn.IPv4 => Keyed(x, y, v => Address(v.IPv4)),
            VmColumn.Identity => Keyed(x, y, v => v.Identity?.Tenant, Natural),
            VmColumn.Provisioning => Keyed(x, y, v => ProvisioningRank(v.Provisioning)),
            _ => Keyed(x, y, v => v.Name, Natural),
        };
        return order != 0 ? order : Natural.Compare(x.Name, y.Name);
    }

    private int Keyed<T>(VmSummary x, VmSummary y, Func<VmSummary, T?> key, IComparer<T>? comparer = null)
    {
        var (a, b) = (key(x), key(y));
        if (a is null || b is null)
        {
            return (a is null).CompareTo(b is null);
        }

        var order = (comparer ?? Comparer<T>.Default).Compare(a, b);
        return Descending ? -order : order;
    }

    private static int? StateRank(VmState state) => state switch
    {
        VmState.Running => 0,
        VmState.Paused => 1,
        VmState.Saved => 2,
        VmState.Off => 3,
        _ => 4,
    };

    private static int? ProvisioningRank(Provisioning provisioning) => provisioning switch
    {
        Provisioning.Failed => 0,
        Provisioning.Pending => 1,
        Provisioning.IdentityOnly => 2,
        Provisioning.Complete => 3,
        _ => null,
    };

    private static uint? Address(string? ipv4) =>
        IPAddress.TryParse(ipv4, out var address) && address.GetAddressBytes() is [var a, var b, var c, var d]
            ? (uint)(a << 24 | b << 16 | c << 8 | d)
            : null;

    /// <summary>Compares runs of digits by value, so hv2 comes before hv10.</summary>
    private sealed class NaturalComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (x is null || y is null)
            {
                return (x is null).CompareTo(y is null);
            }

            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    var (si, sj) = (i, j);
                    while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                    while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                    var (a, b) = (x[si..i].TrimStart('0'), y[sj..j].TrimStart('0'));
                    var order = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
                    if (order != 0)
                    {
                        return order;
                    }
                }
                else
                {
                    var order = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                    if (order != 0)
                    {
                        return order;
                    }

                    i++;
                    j++;
                }
            }

            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
}
