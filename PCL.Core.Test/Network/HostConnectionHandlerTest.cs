using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO.Net.Http;

namespace PCL.Core.Test.Network;

[TestClass]
public sealed class HostConnectionHandlerTest
{
    [TestMethod]
    [DataRow("198.18.0.1", true)]
    [DataRow("198.19.255.254", true)]
    [DataRow("::ffff:198.18.0.229", true)]
    [DataRow("198.17.255.255", false)]
    [DataRow("198.20.0.1", false)]
    [DataRow("150.171.110.65", false)]
    [DataRow("1.1.1.1", false)]
    [DataRow("2606:4700::1", false)]
    public void IsTunFakeIp_ClassifiesExpectedRanges(string ip, bool expected)
    {
        Assert.AreEqual(expected, HostConnectionHandler.IsTunFakeIp(IPAddress.Parse(ip)));
    }
}
