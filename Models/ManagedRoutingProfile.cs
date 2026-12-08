namespace VlessVPN.Models;

public class ManagedRoutingProfile
{
    public string Name { get; set; } = "";
    public string DomainStrategy { get; set; } = "IPIfNonMatch";
    public List<string> BlockSites { get; set; } = new();
    public List<string> BlockIp { get; set; } = new();
    public List<string> ProxySites { get; set; } = new();
    public List<string> ProxyIp { get; set; } = new();
    public List<string> DirectSites { get; set; } = new();
    public List<string> DirectIp { get; set; } = new();
    public string AssetDirectory { get; set; } = "";
    public string LastUpdated { get; set; } = "";
}

public record SubscriptionFetchResult(List<VlessConfig> Servers, string? RoutingHeader);
