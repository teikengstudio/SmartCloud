#:project ../SmartCloud.ClassIsland.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false

using SmartCloud.Client;

var first = Guid.NewGuid();
var second = Guid.NewGuid();
Require(LessonIpc.Match("　语文 ", [(first, "语文"), (second, null)]) == first, "trimmed exact match");
Require(LessonIpc.Match("\uF900", [(first, "\u8C48")]) == first, "NFC canonical equivalence");
Require(LessonIpc.Match("数学", [(first, "數學"), (second, "高等数学")]) is null, "no fuzzy matching");
Require(LessonIpc.Match("语文", [(first, "语文"), (second, " 语文 ")]) is null, "ambiguity");
Require(LessonIpc.Match(null, [(first, null)]) is null, "missing subject");
Require(LessonIpc.Match("???", [(first, "???")]) is null, "placeholder subject");
using var ipc = new LessonIpc();
Require(await ipc.GetSubjectAsync(new CancellationToken(canceled: true)) is null, "cancellation");

if (args is ["--ipc"] or ["--ipc", _])
{
    // The first reverse-pipe handshake can exceed one snapshot deadline on a cold server.
    await ipc.GetLessonAsync(CancellationToken.None);
    var subject = await ipc.GetSubjectAsync(CancellationToken.None);
    var expected = args.Length == 2 ? args[1] : null;
    Require(string.Equals(subject, expected, StringComparison.Ordinal), "live subject lookup");
}

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"Failed: {name}");
}
