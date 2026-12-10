using System;
using System.Threading;

namespace Murmur.App.Meetings
{
    // Receives microphone activity edges. Called only on the detector thread.
    public interface IMicActivitySink
    {
        void Active(string key, int pid, string exeHint);
        void Inactive(string key);
        void Note(string line);
    }

    // An event-driven signal of "an app opened the microphone". Every member except
    // WakeHandle is called on the detector thread (an MTA thread). Sources must not poll:
    // they signal WakeHandle when Service has work.
    public interface IMicActivitySource : IDisposable
    {
        string Name { get; }
        WaitHandle WakeHandle { get; }
        void Start(IMicActivitySink sink);   // throws on failure; the detector carries on without it
        void Service();
        int LiveRegistrations { get; }       // native callbacks/watches still registered
    }
}
