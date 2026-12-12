using System.Runtime.InteropServices;
using System.Text;

namespace WfSysMon;

// Token da API do PixelLab, guardado no Gerenciador de Credenciais do Windows (o mesmo cofre usado
// pelo GitHub CLI): fica cifrado com o login do usuario e so a conta dele, neste PC, consegue le-lo.
// A variavel PIXELLAB_SECRET, se existir, tem prioridade (e a mesma usada pelo pixellab-mcp).
static class PixelLabCredential
{
    public const string EnvVar = "PIXELLAB_SECRET";
    const string Target = "wf-sys-mon:pixellab";

    // Nos testes, o cofre fica em memoria para nao tocar nas credenciais reais.
    internal static Dictionary<string, string>? TestStore { get; set; }

    public static bool FromEnvironment => Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 };

    public static string? Read()
    {
        if (Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } env) return env.Trim();
        if (TestStore is not null) return TestStore.GetValueOrDefault(Target);

        if (!CredRead(Target, CredTypeGeneric, 0, out var ptr)) return null;
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(ptr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == 0) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    // Devolve null em caso de sucesso, ou o motivo da falha.
    public static string? Save(string token)
    {
        if (TestStore is not null)
        {
            TestStore[Target] = token;
            return null;
        }

        var bytes = Encoding.Unicode.GetBytes(token);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var cred = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = Target,
                UserName = "api-token",
                Comment = "wf-sys-mon: PixelLab API token",
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CredPersistLocalMachine,  // so neste PC: nao vai para o perfil itinerante
            };
            return CredWrite(ref cred, 0) ? null : $"CredWrite: {Marshal.GetLastPInvokeError()}";
        }
        finally
        {
            // Apaga a copia em memoria nao gerenciada antes de liberar.
            for (var i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0);
            Marshal.FreeHGlobal(blob);
            Array.Clear(bytes);
        }
    }

    // Devolve null em caso de sucesso (ou se nao havia nada guardado), ou o motivo da falha.
    public static string? Delete()
    {
        if (TestStore is not null)
        {
            TestStore.Remove(Target);
            return null;
        }

        if (CredDelete(Target, CredTypeGeneric, 0)) return null;
        var error = Marshal.GetLastPInvokeError();
        return error == ErrorNotFound ? null : $"CredDelete: {error}";
    }

    const uint CredTypeGeneric = 1;
    const uint CredPersistLocalMachine = 2;
    const int ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    static extern void CredFree(nint buffer);
}
