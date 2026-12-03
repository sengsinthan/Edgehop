// Update signing for Edgehop releases (dev-plan.md, Phase 8). A .NET file-based program, not part of the
// solution: Windows PowerShell 5.1 can't import or export ECDSA keys, so the release scripts run this instead.
//
//   dotnet run --file installer\update-signing.cs -- new-key [--key <path>] [--replace]
//       Creates the ECDSA P-256 signing key once: the private key, encrypted with a password you choose,
//       goes to --key (default %USERPROFILE%\.edgehop\update-signing.key); the public key is written into
//       Edgehop\Update\UpdateKey.cs. Back the key file and its password up: without them no installed
//       copy accepts another update.
//
//   dotnet run --file installer\update-signing.cs -- sign <file> [--key <path>]
//       Writes <file>.sig (64 bytes, IEEE P1363) and checks it against the key in UpdateKey.cs.
//
// The password comes from EDGEHOP_UPDATE_KEY_PASSWORD if set, otherwise it is asked for.
// Run from the repository root (installer\release.ps1 does).

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

const string PasswordVariable = "EDGEHOP_UPDATE_KEY_PASSWORD";
const string KeyFileRelative = @"Edgehop\Update\UpdateKey.cs";
var keyLine = new Regex(@"public static readonly string\? PublicKey = (null|""(?<key>[A-Za-z0-9+/=]*)"");");

try
{
    return args switch
    {
        ["new-key", .. var rest] => NewKey(rest),
        ["sign", var file, .. var rest] => Sign(file, rest),
        _ => Usage(),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

int Usage()
{
    Console.Error.WriteLine("usage: update-signing.cs new-key [--key <path>] [--replace]");
    Console.Error.WriteLine("       update-signing.cs sign <file> [--key <path>]");
    return 2;
}

int NewKey(string[] options)
{
    var keyPath = Option(options, "--key") ?? DefaultKeyPath();
    var replace = options.Contains("--replace");
    var source = File.ReadAllText(KeyFileRelative);
    var current = keyLine.Match(source);
    if (!current.Success)
        throw new InvalidOperationException($"{KeyFileRelative} has no PublicKey line. Run this from the repository root.");

    if (!replace && (File.Exists(keyPath) || current.Groups["key"].Success))
    {
        Console.Error.WriteLine($"A signing key already exists ({(File.Exists(keyPath) ? keyPath : KeyFileRelative)}).");
        Console.Error.WriteLine("Replacing it means installed copies stop accepting updates until users install one release by hand.");
        Console.Error.WriteLine("If that is really what you want, run again with --replace.");
        return 1;
    }

    var password = Environment.GetEnvironmentVariable(PasswordVariable) ?? AskNewPassword();
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password,
        new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
    var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyPath))!);
    File.WriteAllText(keyPath, pem + "\n");
    File.WriteAllText(KeyFileRelative, keyLine.Replace(source, $"public static readonly string? PublicKey = \"{publicKey}\";", 1));

    Console.WriteLine($"Private key (encrypted): {Path.GetFullPath(keyPath)}");
    Console.WriteLine($"Public key written to {KeyFileRelative}: {publicKey}");
    Console.WriteLine("Back up the key file and its password somewhere safe (not in the repository). Commit UpdateKey.cs.");
    return 0;
}

int Sign(string file, string[] options)
{
    var keyPath = Option(options, "--key") ?? DefaultKeyPath();
    if (!File.Exists(keyPath))
        throw new InvalidOperationException($"No signing key at {keyPath}. Create it once with: new-key");

    var publicKey = keyLine.Match(File.ReadAllText(KeyFileRelative)) is { Success: true } m && m.Groups["key"].Success
        ? m.Groups["key"].Value
        : throw new InvalidOperationException($"{KeyFileRelative} has no public key yet. Create the key with: new-key");

    var password = Environment.GetEnvironmentVariable(PasswordVariable) ?? AskPassword("Signing key password: ");
    using var key = ECDsa.Create();
    key.ImportFromEncryptedPem(File.ReadAllText(keyPath), password);

    var data = File.ReadAllBytes(file);
    var signature = key.SignData(data, HashAlgorithmName.SHA256); // IEEE P1363: r ‖ s, 64 bytes for P-256

    // The same check the app makes: never publish a signature the installed copies would reject.
    using var verifier = ECDsa.Create();
    verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
    if (signature.Length != 64 || !verifier.VerifyData(data, signature, HashAlgorithmName.SHA256))
        throw new InvalidOperationException($"The key at {keyPath} doesn't match the public key in {KeyFileRelative}.");

    File.WriteAllBytes(file + ".sig", signature);
    Console.WriteLine($"Signed: {file}.sig");
    return 0;
}

static string DefaultKeyPath() =>
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".edgehop", "update-signing.key");

static string? Option(string[] options, string name)
{
    var index = Array.IndexOf(options, name);
    return index >= 0 && index + 1 < options.Length ? options[index + 1] : null;
}

static string AskNewPassword()
{
    while (true)
    {
        var first = AskPassword("New password for the signing key (at least 12 characters): ");
        if (first.Length < 12)
        {
            Console.Error.WriteLine("Too short.");
            continue;
        }

        if (AskPassword("Again: ") == first)
            return first;
        Console.Error.WriteLine("The two don't match.");
    }
}

static string AskPassword(string prompt)
{
    Console.Write(prompt);
    if (Console.IsInputRedirected)
        return Console.ReadLine() ?? throw new InvalidOperationException("No password given.");

    var password = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
            break;
        if (key.Key == ConsoleKey.Backspace)
        {
            if (password.Length > 0)
                password.Length--;
            continue;
        }

        if (!char.IsControl(key.KeyChar))
            password.Append(key.KeyChar);
    }

    Console.WriteLine();
    return password.ToString();
}
