using Wyden.Core.Models;

namespace Wyden.Core.Interfaces;

public interface ISeasonalService
{
    SeasonMode CurrentSeason { get; }
    SeasonMode ActiveSeason { get; }
    bool IsWinterActive { get; }
    bool IsElectronModeAvailable { get; }

    SeasonMode EvaluateDate(DateTime date);
    void Refresh();
}
