namespace EtherBus.Core;

/// <summary>
/// Pure immutable lookup table parsed from standard Linux/USB-IF usb.ids files.
/// </summary>
public sealed class UsbIdsCatalog
{
    private readonly Dictionary<string, string> _vendors;
    private readonly Dictionary<string, string> _products;

    public static UsbIdsCatalog Empty { get; } = new(new(), new());

    private UsbIdsCatalog(Dictionary<string, string> vendors, Dictionary<string, string> products)
    {
        _vendors = vendors;
        _products = products;
    }

    public int VendorCount => _vendors.Count;
    public int ProductCount => _products.Count;

    public static UsbIdsCatalog Parse(TextReader reader)
    {
        var vendors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var products = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? currentVendor = null;

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            // Stop at device class definitions section ("C 00 ...")
            if (line[0] == 'C' && line.Length > 1 && line[1] == ' ')
            {
                break;
            }

            if (line[0] == '\t')
            {
                if (currentVendor is null || line.Length < 7 || line[1] == '\t')
                {
                    continue;
                }

                string pid = line.Substring(1, 4);
                string name = line[5..].Trim();
                if (name.Length > 0)
                {
                    products[$"{currentVendor}:{pid}"] = name;
                }
            }
            else if (line.Length >= 6)
            {
                string vid = line[..4];
                string name = line[4..].Trim();
                if (IsHex4(vid) && name.Length > 0)
                {
                    currentVendor = vid.ToLowerInvariant();
                    vendors[currentVendor] = name;
                }
            }
        }

        return new UsbIdsCatalog(vendors, products);
    }

    public string? LookupDisplayName(string? vendorId, string? productId)
    {
        if (string.IsNullOrWhiteSpace(vendorId))
        {
            return null;
        }

        string vid = vendorId.Trim().ToLowerInvariant();
        string pid = productId?.Trim().ToLowerInvariant() ?? string.Empty;

        _vendors.TryGetValue(vid, out string? vendorName);
        if (!string.IsNullOrEmpty(pid) && _products.TryGetValue($"{vid}:{pid}", out string? productName))
        {
            return !string.IsNullOrEmpty(vendorName) && !productName.Contains(vendorName, StringComparison.OrdinalIgnoreCase)
                ? $"{vendorName} {productName}"
                : productName;
        }

        return vendorName;
    }

    private static bool IsHex4(string s) =>
        s.Length == 4 && s.All(Uri.IsHexDigit);
}
