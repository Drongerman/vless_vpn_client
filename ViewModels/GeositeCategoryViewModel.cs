using CommunityToolkit.Mvvm.ComponentModel;
using VlessVPN.Services;

namespace VlessVPN.ViewModels;

/// <summary>
/// VM одной категории geosite (google, telegram, netflix...). Хранит 2 флага:
/// идёт ли через VPN (Force) и/или напрямую (Bypass). Сами правила прописываются
/// в AppSettings.ForceProxyDomains / BypassDomains как "geosite:{name}" — callback'и
/// сверху (MainViewModel) реагируют на toggle и синхронизируют списки.
/// </summary>
public partial class GeositeCategoryViewModel : ObservableObject
{
    public string Name { get; }
    public int DomainCount { get; }
    public string Rule => $"geosite:{Name}";
    public string DisplayName => $"{Name}  ·  {DomainCount}";

    // Silent-set используется при синхронизации из custom-textbox, чтобы не вызвать
    // обратно MainViewModel'овский OnPropertyChanged → потенциальная рекурсия.
    private bool _suppressNotification;

    [ObservableProperty]
    private bool _isForce;

    [ObservableProperty]
    private bool _isBypass;

    public GeositeCategoryViewModel(GeositeCategory source)
    {
        Name = source.Name;
        DomainCount = source.DomainCount;
    }

    public void SetStateSilently(bool isForce, bool isBypass)
    {
        _suppressNotification = true;
        try
        {
            IsForce = isForce;
            IsBypass = isBypass;
        }
        finally
        {
            _suppressNotification = false;
        }
    }

    public bool IsNotificationSuppressed => _suppressNotification;
}
