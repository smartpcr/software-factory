// -----------------------------------------------------------------------
// <copyright file="LocalBrowserIdentityRowTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests.Auth;

using System.Net;
using Forge.Api.Auth;
using Xunit;
using Row = Forge.Api.Auth.LocalBrowserIdentity.TcpRow;

/// <summary>
/// Which TCP-table row proves the local browser's process. Windows reports the CLIENT
/// side of an open loopback connection in a state other than ESTABLISHED for 1-3% of
/// checks (measured 2026-12-08: 0, CLOSED, LISTEN, FIN_WAIT1), so liveness comes from
/// the server-side row and the client row only has to be the single live owner row.
/// </summary>
public class LocalBrowserIdentityRowTests
{
    private const int Me = 4242;
    private const int Browser = 777;
    private static readonly IPAddress Lo = IPAddress.Loopback;

    private static Row Server(int state = 5, int pid = Me) => new(state, Lo, 5180, Lo, 50001, pid);

    private static Row Client(int state = 5, int pid = Browser, int port = 50001) => new(state, Lo, port, Lo, 5180, pid);

    private static int? Select(params Row[] rows) =>
        LocalBrowserIdentity.SelectPeerProcess(rows, Lo, 50001, Lo, 5180, Me);

    [Theory]
    [InlineData(5)] // ESTABLISHED
    [InlineData(0)]
    [InlineData(1)] // CLOSED
    [InlineData(2)] // LISTEN
    [InlineData(6)] // FIN_WAIT1
    public void Client_Row_State_Does_Not_Matter_When_The_Server_Row_Is_Established(int clientState)
    {
        Assert.Equal(Browser, Select(Server(), Client(clientState)));
    }

    [Theory]
    [InlineData(11)] // TIME_WAIT
    [InlineData(12)] // DELETE_TCB
    public void A_Closing_Client_Row_Is_Not_A_Live_Owner(int clientState)
    {
        Assert.Null(Select(Server(), Client(clientState)));
    }

    [Fact]
    public void No_Established_Server_Row_Owned_By_This_Process_Fails_Closed()
    {
        Assert.Null(Select(Client()));
        Assert.Null(Select(Server(state: 1), Client()));
        Assert.Null(Select(Server(pid: 999), Client()));
    }

    [Fact]
    public void Zero_Or_Several_Client_Rows_Fail_Closed()
    {
        Assert.Null(Select(Server()));
        Assert.Null(Select(Server(), Client(pid: 0)));
        Assert.Null(Select(Server(), Client(pid: Browser), Client(pid: 888)));
    }

    [Fact]
    public void Rows_For_Other_Endpoints_Are_Ignored()
    {
        Assert.Equal(Browser, Select(Server(), Client(), Client(port: 50002, pid: 888), new Row(5, Lo, 6000, Lo, 50001, Me)));
    }
}
