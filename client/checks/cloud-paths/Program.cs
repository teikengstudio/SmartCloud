using SmartCloud.Desktop;

string directory = Path.Combine(Path.GetTempPath(), $"smartcloud-paths-{Guid.NewGuid():N}");
try
{
    string map = Path.Combine(directory, "endpoint.json");
    var aliases = new SharedPathAliases(map);
    aliases.Remember([71, 42]);
    Check(aliases.FindAlias(42) == "001" && aliases.FindAlias(71) == "002", "Allocate in disk-ID order.");
    aliases.Remember([42, 71]);
    Check(aliases.FindDisk(1) == 42 && aliases.FindDisk(2) == 71, "Reordering does not change aliases.");

    var reloaded = new SharedPathAliases(map);
    reloaded.Remember([12, 71]);
    Check(reloaded.FindAlias(12) == "003" && reloaded.FindDisk(1) == 42, "Reload and reserve a removed disk's alias.");
    Check(aliases.FindDisk(3) == 12, "Resolve an alias appended by another reader's session.");
    Check(new SharedPathAliases(Path.Combine(directory, "other-endpoint.json")).FindDisk(1) is null, "Isolate endpoints.");

    reloaded.Remember(Enumerable.Range(1000, 99).Select(i => (long)i).ToHashSet());
    Check(reloaded.FindDisk(99) == 1095 && reloaded.FindAlias(1096) is null && reloaded.FindDisk(0) is null, "Stop at 099 without reusing aliases.");

    Check(CloudPathSyntax.IsStaffLogin("10437") && CloudPathSyntax.IsStaffLogin("00437"), "Accept five ASCII digits including leading zeroes.");
    Check(!CloudPathSyntax.IsStaffLogin("１０４３７") && !CloudPathSyntax.IsStaffLogin(" 10437 ") && !CloudPathSyntax.IsStaffLogin("1043"), "Reject non-exact staff logins.");
    Check(CloudPathSyntax.IsSharedAlias("001") && !CloudPathSyntax.IsSharedAlias("101") && !CloudPathSyntax.IsSharedAlias("0０1"), "Recognize only three-digit ASCII aliases starting at zero.");
    Check(CloudPathSyntax.Format("10437", []) == "10437", "Copy a root without a separator.");
    string? path = CloudPathSyntax.Format("001", ["课件", "讲义.pdf"]);
    Check(path == @"001\课件\讲义.pdf" && CloudPathSyntax.Split(path) is ["001", "课件", "讲义.pdf"], "Round-trip nested names and Unicode.");
    Check(CloudPathSyntax.Split("10437/课件") is ["10437", "课件"], "Accept a forward slash on input.");
    Check(CloudPathSyntax.Split(@"\\001\课件") is null && CloudPathSyntax.Split(@"001\..\other") is null &&
        CloudPathSyntax.Format("001", ["part/name"]) is null, "Reject UNC, traversal and names that can't round-trip.");

    Console.WriteLine("Cloud path checks passed.");
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
}

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}
