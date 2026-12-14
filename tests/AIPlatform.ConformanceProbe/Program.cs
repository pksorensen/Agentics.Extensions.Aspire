// ai-platform/1 data-plane conformance probe. Plain HTTP against any platform URL.
//
//   dotnet run -- <platform-url> [options]
//
//   --user <username>          who signs in (emulator demo approval); default: the first demo user
//   --token <access token>     a develop-scoped token, instead of signing in with the device flow
//   --admin-user <username>    an admin, for the kill-switch check (emulator demo approval)
//   --admin-token <token>      an admin-scoped token, instead of --admin-user
//   --models a,b               probe only these platform models (default: the whole catalogue)
//   --project <id>             the project to register in (default: probe)
//   --inspect <url>            GET returns the last request the upstream received as
//                              {"path","headers":{name:value},"body"}; enables the checks about what goes upstream
//   --inspect-header n=v       a header for that GET (e.g. an admin key)
//   --fixture                  the inspected upstream is the kit's fixture upstream (FAKE_VENDOR=fixture in
//                              tests/AIPlatform.FakeVendors, spec Appendix A issue 42): it answers [[fake:NAME]] on
//                              demand and plants upstream identifiers, which the fixture rows need
//   --anthropic-beta <value>   a beta value on the platform's allow-list, to check it is relayed unchanged (D9.1-3)
//   --out <file>               also write the table to a file
//
// It signs in (§7), registers apps in one project (§8), mints keys, checks the rows of spec Appendix C, and removes
// its registrations where the platform offers §8.21. A requirement it cannot provoke on this platform is N-A, never
// FAIL. Exit code 1 when a MUST fails. The probe itself is in Probe.cs.
using AIPlatform.ConformanceProbe;

var options = Options.Parse(args);
if (options is null)
{
    Console.Error.WriteLine("usage: <platform-url> [--user u] [--token t] [--admin-user u] [--admin-token t] [--models a,b] [--project p] [--inspect url] [--inspect-header n=v] [--fixture] [--anthropic-beta v] [--out file]");
    return 2;
}
var probe = new Probe(options);
try { await probe.RunAsync(); }
catch (Exception e) { probe.Stopped = e.Message; }
var table = probe.Table();
Console.WriteLine(table);
if (options.Out is not null) File.WriteAllText(options.Out, table + Environment.NewLine);
return probe.MustFailed ? 1 : 0;
