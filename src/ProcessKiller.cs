using System.ComponentModel;
using System.Diagnostics;
using static WfSysMon.L;

namespace WfSysMon;

// Encerra processos da aba Processos. Confere nome e hora de inicio antes de matar: se o PID ja foi
// reaproveitado por outro programa desde a ultima leitura, ele fica de fora.
static class ProcessKiller
{
    // null quando todos terminaram; senao, um resumo do que falhou.
    public static string? Kill(IReadOnlyList<ProcessInfo> targets)
    {
        var failed = new List<string>();
        var denied = false;
        foreach (var target in targets)
        {
            try
            {
                using var process = Process.GetProcessById(target.Pid);
                if (!SameName(process.ProcessName, target.Name)) continue;  // o PID agora e de outro processo
                process.Kill();
                process.WaitForExit(2000);
            }
            catch (ArgumentException)
            {
                // ja tinha terminado
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 5)
            {
                denied = true;
                failed.Add(target.Name);
            }
            catch (Exception)
            {
                failed.Add(target.Name);
            }
        }

        if (failed.Count == 0) return null;
        var names = string.Join(", ", failed.Distinct(StringComparer.OrdinalIgnoreCase).Take(5)) + (failed.Count > 5 ? "…" : "");
        return denied
            ? T($"Acesso negado ao encerrar {names}: rode o monitor como administrador.", $"Access denied ending {names}: run the monitor as administrator.")
            : T($"Não foi possível encerrar {names}.", $"Could not end {names}.");
    }

    // Process.ProcessName vem sem ".exe"; o nome da lista, com.
    internal static bool SameName(string processName, string listed) =>
        string.Equals(processName, listed, StringComparison.OrdinalIgnoreCase)
        || string.Equals(processName + ".exe", listed, StringComparison.OrdinalIgnoreCase);
}
