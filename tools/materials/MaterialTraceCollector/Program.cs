using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using System.Diagnostics.Tracing;
using System.Text.Json;

if(args.Length!=3)throw new ArgumentException("PID output.jsonl stop-file");
var client=new DiagnosticsClient(int.Parse(args[0]));
using var session=client.StartEventPipeSession(new[]{new EventPipeProvider("OmniDownloader-WindowMaterials",EventLevel.Informational)},false);
using var writer=new StreamWriter(args[1]){AutoFlush=true};
using var source=new EventPipeEventSource(session.EventStream);
source.Dynamic.All+=e=>
{
    if(e.ProviderName!="OmniDownloader-WindowMaterials")return;
    writer.WriteLine(JsonSerializer.Serialize(new{ms=e.TimeStampRelativeMSec,tid=e.ThreadID,name=e.EventName,payload=e.PayloadNames.ToDictionary(n=>n,n=>e.PayloadByName(n))}));
};
var stopping=Task.Run(async()=>
{
    while(!File.Exists(args[2]))await Task.Delay(200);
    session.Stop();
});
Console.WriteLine("TRACE_SESSION_READY");
source.Process();
await stopping;
