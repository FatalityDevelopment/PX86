using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal interface ILanBackend : IDisposable
    {
        string Details { get; }
        string LastError { get; }
        bool Open(string adapterName);
        bool Send(byte[] frame, int length);
        void CheckNetworkQueue();
    }
}
