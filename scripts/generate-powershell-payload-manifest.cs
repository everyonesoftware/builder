// Run: dotnet run scripts/generate-powershell-payload-manifest.cs -- <PSES zip> <pwsh zip> <manifest path>
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

if (args.Length != 3) throw new ArgumentException("Expected the two official ZIPs and output path.");
using var output = new StreamWriter(args[2], false, new UTF8Encoding(false)) { NewLine = "\n" };
Write(args[0], "services", "5084f0326cc88539e9d880b08f6c52ce5be4672bb8ecee8921e35f8895a6b9d7");
Write(args[1], "runtime", "8f4c3878c8da9a5a599c23294fd585ab3c4269a4ec140cf18b7904cdca132a48");

void Write(string path, string directory, string digest)
{
    using var file = File.OpenRead(path);
    if (!SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(digest)))
        throw new InvalidDataException("The archive does not match the release pin.");
    file.Position = 0;
    using var archive = new ZipArchive(file, ZipArchiveMode.Read);
    foreach (var entry in archive.Entries.Where(entry => entry.Name.Length != 0).OrderBy(entry => entry.FullName, StringComparer.Ordinal))
    {
        using var contents = entry.Open();
        output.WriteLine($"{Convert.ToHexStringLower(SHA256.HashData(contents))}\t{entry.Length.ToString(CultureInfo.InvariantCulture)}\t{directory}/{entry.FullName}");
    }
}
