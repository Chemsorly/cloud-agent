// Runs one phase of the protocol test against a real tool and records every message. A phase is what happens in one
// container; a script outside strings them together. Exit code: 0 all passed, 1 something failed, 2 wrong use.
using CloudAgent.AcpProbe;

if (args is not [var toolName, var phase] || Tool.Find(toolName) is not { } tool || !Phases.All.ContainsKey(phase))
{
    Console.Error.WriteLine($"Usage: acp-probe <{string.Join('|', Tool.Names)}> <{string.Join('|', Phases.All.Keys)}>");
    return 2;
}

await using var probe = new Probe(tool, phase);
await Phases.All[phase](probe);
return probe.Failed ? 1 : 0;
