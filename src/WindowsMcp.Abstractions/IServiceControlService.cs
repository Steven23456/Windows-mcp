using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Abstractions;

public interface IServiceControlService
{
    Task<ServiceDto[]> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// P5 SVC-4: kernel and file-system drivers: <c>ServiceController.GetDevices()</c> rows with the
    /// start type from the registry Start value first, then the SCM; plus registry-only Type 1/2
    /// drivers as Status <c>NotLoaded</c>.
    /// </summary>
    Task<ServiceDto[]> ListDriversAsync(CancellationToken ct = default);
    Task<ServiceDto> GetStatusAsync(string name, CancellationToken ct = default);
    Task StartAsync(string name, CancellationToken ct = default);
    Task StopAsync(string name, CancellationToken ct = default);
    Task RestartAsync(string name, CancellationToken ct = default);
}
