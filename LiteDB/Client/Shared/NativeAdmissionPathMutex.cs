using System;
using System.IO;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>The cross-process mutex for one canonical database path (<see cref="NativeAdmission.EnterPath"/>).</summary>
    internal sealed class NativeAdmissionPathMutex : IDisposable
    {
        private readonly Mutex _mutex;

        internal NativeAdmissionPathMutex(string filename)
        {
            _mutex = SharedMutexFactory.Create("LiteDB.Admission.Path." + SharedMutexNameFactory.CreateUsingSha1(filename));
            try
            {
                try { if (!SharedNamedMutexWait.WaitOne(_mutex, TimeSpan.FromSeconds(5))) throw new IOException("Database admission is busy; retry opening."); }
                catch (AbandonedMutexException) { }
            }
            catch { _mutex.Dispose(); throw; }
        }

        public void Dispose() { try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); } }
    }
}
