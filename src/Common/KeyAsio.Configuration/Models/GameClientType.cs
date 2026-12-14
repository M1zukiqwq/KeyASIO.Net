using System.ComponentModel;

namespace KeyAsio.Configuration.Models;

public enum GameClientType
{
    [Description("Client_Stable")]
    Stable,

    [Description("Client_Lazer")]
    Lazer
}
