using CK.Cris;

namespace CK.IO.DeviceModel;

public partial interface ICommandDeviceName : ICommandPart
{
    public string DeviceName { get; set; }
}
