using System;

namespace NoSave.Services.Interfaces
{
    public interface IRadminSyncService : IDisposable
    {
        event Action<bool> StateReceived;
        event Action StatusChanged;

        bool IsBound { get; }
        int PlayerCount { get; }
        string LocalAddress { get; }
        string ConfiguredPeersText { get; }
        string LastError { get; }
        string TransportStatus { get; }
        bool ListedOwnAddress { get; }

        void Publish(bool ruleActive);
    }
}
