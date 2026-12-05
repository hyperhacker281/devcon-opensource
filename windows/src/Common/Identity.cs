using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DevCon
{
    /// <summary>
    /// The long-lived ECDSA P-256 device key + self-signed certificate (CN = device id), PROTOCOL §1.2.
    /// First choice: a non-exportable key in the TPM ("Microsoft Platform Crypto Provider").
    /// Fallback: a software key whose PKCS#8 is protected with DPAPI (LocalMachine for the service,
    /// CurrentUser for the tray's client key). The certificate DER is stored so the fingerprint never changes.
    /// </summary>
    sealed class DeviceIdentity
    {
        public X509Certificate2 Cert { get; private set; }
        public string DeviceId { get; private set; }
        public string Fingerprint { get; private set; }
        public string KeyKind { get; private set; }          // "tpm" | "dpapi"

        const string PcpProvider = "Microsoft Platform Crypto Provider";
        static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("DevCon device key v1");

        sealed class Meta { public string Kind { get; set; } public string KeyName { get; set; } public long Created { get; set; } }

        /// <param name="dir">folder for cert.der / key.bin / identity.json</param>
        /// <param name="keyName">CNG key container name</param>
        /// <param name="machine">true = machine key (service), false = per-user key (tray)</param>
        public static DeviceIdentity LoadOrCreate(string dir, string keyName, bool machine)
        {
            Directory.CreateDirectory(dir);
            var metaFile = Path.Combine(dir, "identity.json");
            var certFile = Path.Combine(dir, "cert.der");
            if (File.Exists(metaFile) && File.Exists(certFile))
            {
                try
                {
                    var meta = J.D<Meta>(File.ReadAllText(metaFile));
                    var id = Load(dir, meta, File.ReadAllBytes(certFile), machine);
                    if (id != null) return id;
                }
                catch (Exception e) { Log.Write("identity load failed, creating a new one (peers must pair again): " + e.Message); }
            }
            return Create(dir, keyName, machine);
        }

        static DeviceIdentity Load(string dir, Meta meta, byte[] der, bool machine)
        {
            var pub = new X509Certificate2(der);
            X509Certificate2 full;
            if (meta.Kind == "tpm")
            {
                var key = CngKey.Open(meta.KeyName, new CngProvider(PcpProvider), machine ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None);
                full = pub.CopyWithPrivateKey(new ECDsaCng(key));
            }
            else
            {
                var blob = File.ReadAllBytes(Path.Combine(dir, "key.bin"));
                var pkcs8 = ProtectedData.Unprotect(blob, Entropy, machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser);
                using var ec = ECDsa.Create();
                ec.ImportPkcs8PrivateKey(pkcs8, out _);
                CryptographicOperations.ZeroMemory(pkcs8);
                full = Persistable(pub.CopyWithPrivateKey(ec), machine);
            }
            return Make(full, meta.Kind);
        }

        static DeviceIdentity Create(string dir, string keyName, bool machine)
        {
            X509Certificate2 cert = null; string kind = null;
            try
            {
                var p = new CngKeyCreationParameters
                {
                    Provider = new CngProvider(PcpProvider),
                    KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey | (machine ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None),
                    ExportPolicy = CngExportPolicies.None,
                };
                var key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, p);
                var ec = new ECDsaCng(key);          // kept alive: the certificate refers to this persisted key
                cert = SelfSigned(ec);
                kind = "tpm";
            }
            catch (Exception e)
            {
                Log.Write("TPM key unavailable, using a DPAPI-protected software key: " + e.Message);
            }
            if (cert == null)
            {
                using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var signed = SelfSigned(ec);
                var pkcs8 = ec.ExportPkcs8PrivateKey();
                File.WriteAllBytes(Path.Combine(dir, "key.bin"),
                    ProtectedData.Protect(pkcs8, Entropy, machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser));
                CryptographicOperations.ZeroMemory(pkcs8);
                cert = Persistable(signed, machine);
                kind = "dpapi";
            }
            File.WriteAllBytes(Path.Combine(dir, "cert.der"), cert.RawData);
            J.WriteFileAtomic(Path.Combine(dir, "identity.json"), J.S(new Meta { Kind = kind, KeyName = keyName, Created = Const.Now }));
            Log.Write($"created device identity ({kind})");
            return Make(cert, kind);
        }

        static X509Certificate2 SelfSigned(ECDsa ec)
        {
            var id = Ids.DeviceIdFromSpki(ec.ExportSubjectPublicKeyInfo());
            var req = new CertificateRequest("CN=" + id, ec, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
            {
                new Oid("1.3.6.1.5.5.7.3.1"),   // serverAuth
                new Oid("1.3.6.1.5.5.7.3.2"),   // clientAuth
            }, false));
            var now = DateTimeOffset.UtcNow;
            return req.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
        }

        /// <summary>SChannel can't use an ephemeral (in-memory) key for TLS: round-trip through PFX so the key gets a container.</summary>
        static X509Certificate2 Persistable(X509Certificate2 withKey, bool machine)
        {
            var pw = Ids.Token(18);
            var pfx = withKey.Export(X509ContentType.Pkcs12, pw);
            return new X509Certificate2(pfx, pw, machine ? X509KeyStorageFlags.MachineKeySet : X509KeyStorageFlags.UserKeySet);
        }

        static DeviceIdentity Make(X509Certificate2 cert, string kind) => new DeviceIdentity
        {
            Cert = cert,
            DeviceId = Ids.DeviceId(cert),
            Fingerprint = Ids.Fingerprint(cert.RawData),
            KeyKind = kind,
        };

        /// <summary>Uninstall: drop the TPM key and the files.</summary>
        public static void Delete(string dir, bool machine)
        {
            try
            {
                var metaFile = Path.Combine(dir, "identity.json");
                if (File.Exists(metaFile))
                {
                    var meta = J.D<Meta>(File.ReadAllText(metaFile));
                    if (meta?.Kind == "tpm")
                        using (var key = CngKey.Open(meta.KeyName, new CngProvider(PcpProvider), machine ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None))
                            key.Delete();
                }
            }
            catch (Exception e) { Log.Write("identity delete: " + e.Message); }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
