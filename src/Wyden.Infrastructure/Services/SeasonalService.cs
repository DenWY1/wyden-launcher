using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Services;

public sealed class SeasonalService : ISeasonalService
{
    private readonly ISettingsStore _settingsStore;

    public SeasonalService(ISettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        CurrentSeason = EvaluateDate(DateTime.Now);
    }

    public SeasonMode CurrentSeason { get; private set; }

    public SeasonMode ActiveSeason =>
        _settingsStore.Current.SeasonalEffectsEnabled ? CurrentSeason : SeasonMode.None;

    public bool IsWinterActive => ActiveSeason == SeasonMode.Winter;

    public bool IsElectronModeAvailable => ActiveSeason == SeasonMode.AprilFools;

    public SeasonMode EvaluateDate(DateTime date)
    {
        if ((date.Month == 12 && date.Day >= 15) || (date.Month == 1 && date.Day <= 15))
            return SeasonMode.Winter;

        if (date.Month == 4 && date.Day == 1)
            return SeasonMode.AprilFools;

        return SeasonMode.None;
    }

    public void Refresh()
    {
        CurrentSeason = EvaluateDate(DateTime.Now);
    }
}
