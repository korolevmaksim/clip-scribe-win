using System.Security.Cryptography;
using System.Text;

namespace ClipScribe.Core;

internal sealed class Credentials(LocalFiles files)
{
    private string FileFor(Service service) => Path.Combine(files.Root, $"key-{service}.dat");
    public bool Has(Service service) => File.Exists(FileFor(service));

    public string? Get(Service service)
    {
        if (!Has(service)) return null;
        var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(FileFor(service)), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Save(Service service, string key)
    {
        var path = FileFor(service);
        var bytes = Encoding.UTF8.GetBytes(key.Trim());
        try
        {
            if (bytes.Length == 0) { File.Delete(path); return; }
            File.WriteAllBytes(path + ".tmp", ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(path + ".tmp", path, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
