/*
 * GeositeService.cs — мини-парсер v2fly geosite.dat (protobuf wire format).
 *
 * Формат (реверс v2fly SiteGroupList):
 *   SiteGroupList { repeated SiteGroup site_group = 1; }
 *   SiteGroup     { string tag = 1; repeated Domain domain = 2; }
 *   Domain        { enum Type = 1; string value = 2; repeated Attribute attr = 3; }
 *
 * Нам нужны только tag категории и количество Domain-записей в ней —
 * детали доменов оставляем xray. Поэтому пишем минимальный варинт-ридер
 * без зависимости от Google.Protobuf.
 */

using System.IO;
using System.Text;

namespace VlessVPN.Services;

public record GeositeCategory(string Name, int DomainCount)
{
    public string Rule => $"geosite:{Name}";
    public string DisplayName => $"{Name} · {DomainCount}";
}

public static class GeositeService
{
    /// <summary>
    /// Читает geosite.dat из указанной директории xray-core. Возвращает пустой список,
    /// если файла нет или парсинг провалился (чтобы не ломать запуск приложения).
    /// </summary>
    public static List<GeositeCategory> LoadCategories(string xrayCoreDir)
    {
        try
        {
            var path = Path.Combine(xrayCoreDir, "geosite.dat");
            if (!File.Exists(path)) return new();
            var bytes = File.ReadAllBytes(path);
            var categories = Parse(bytes);
            // Удобнее по алфавиту в UI, при одинаковых именах — без сортировки.
            categories.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return categories;
        }
        catch
        {
            return new();
        }
    }

    private static List<GeositeCategory> Parse(byte[] bytes)
    {
        var result = new List<GeositeCategory>();
        int pos = 0;
        while (pos < bytes.Length)
        {
            var tag = ReadVarint(bytes, ref pos);
            var fieldNum = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            // Top-level SiteGroupList: ждём field 1, wire type 2 (embedded SiteGroup).
            if (fieldNum != 1 || wireType != 2)
            {
                SkipField(bytes, ref pos, wireType);
                continue;
            }
            var groupLen = (int)ReadVarint(bytes, ref pos);
            var groupEnd = pos + groupLen;
            string name = "";
            int domainCount = 0;
            while (pos < groupEnd)
            {
                var innerTag = ReadVarint(bytes, ref pos);
                var innerField = (int)(innerTag >> 3);
                var innerWire = (int)(innerTag & 7);
                if (innerField == 1 && innerWire == 2)
                {
                    // tag (string)
                    var strLen = (int)ReadVarint(bytes, ref pos);
                    name = Encoding.UTF8.GetString(bytes, pos, strLen);
                    pos += strLen;
                }
                else if (innerField == 2 && innerWire == 2)
                {
                    // Domain — считаем, не разбирая.
                    var subLen = (int)ReadVarint(bytes, ref pos);
                    pos += subLen;
                    domainCount++;
                }
                else
                {
                    SkipField(bytes, ref pos, innerWire);
                }
            }
            if (!string.IsNullOrEmpty(name))
                result.Add(new GeositeCategory(name.ToLowerInvariant(), domainCount));
        }
        return result;
    }

    private static ulong ReadVarint(byte[] b, ref int pos)
    {
        ulong value = 0;
        int shift = 0;
        while (true)
        {
            if (pos >= b.Length)
                throw new InvalidDataException("Unexpected end of stream while reading varint.");
            var bt = b[pos++];
            value |= (ulong)(bt & 0x7F) << shift;
            if ((bt & 0x80) == 0) break;
            shift += 7;
            if (shift > 63)
                throw new InvalidDataException("Varint too long.");
        }
        return value;
    }

    private static void SkipField(byte[] b, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0: ReadVarint(b, ref pos); break;           // varint
            case 1: pos += 8; break;                          // 64-bit
            case 2:                                           // length-delimited
                var len = (int)ReadVarint(b, ref pos);
                pos += len;
                break;
            case 5: pos += 4; break;                          // 32-bit
            default:
                throw new InvalidDataException($"Unsupported wire type {wireType}.");
        }
    }
}
