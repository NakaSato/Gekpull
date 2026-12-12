using System.Collections.ObjectModel;
using System.Threading.Tasks;

namespace Gekpull.ViewModels;

/// <summary>What a simulator network needs from the app: the list of networks and their tabs.</summary>
public interface ISimulatorHost
{
    ObservableCollection<SimulatorViewModel> Simulators { get; }
    void Open(IDocument doc);
    SimulatorViewModel AddSimulatorNetwork(bool open);
    Task RemoveSimulatorNetworkAsync(SimulatorViewModel sim);
}
