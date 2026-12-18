using CK.Cris;

namespace CK.IO.DeviceModel;

/// <summary>
/// Command part that targets anything that is bound to a topic mangaed by any kind of device host,
/// a specific device host or a specific device.
/// </summary>
public partial interface ICommandDeviceTopics : ICommandPart, ICommand<IStandardResultPart>
{
    IList<string> Topics { get; }
}
