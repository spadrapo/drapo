using Microsoft.AspNetCore.SignalR;
using Sysphera.Middleware.Drapo.Request;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Sysphera.Middleware.Drapo.Pipe
{
    public class DrapoPlumber : IDrapoPlumber
    {
        private readonly DrapoMiddlewareOptions _options;
        private readonly IDrapoRequestReader _requestReader;
        private readonly IHubContext<DrapoPlumberHub> _hub;
        private readonly IDrapoConnectionManager _connectionManager;

        public DrapoPlumber(DrapoMiddlewareOptions options, IDrapoRequestReader requestHeaderReader, IHubContext<DrapoPlumberHub> hub, IDrapoConnectionManager connectionManager)
        {
            this._options = options;
            this._requestReader = requestHeaderReader;
            this._hub = hub;
            _connectionManager = connectionManager;
        }

        public async Task<bool> Send(DrapoPipeMessage message, DrapoPipeAudienceType recipient, string connectionId = null)
        {
            IClientProxy proxy = await this.GetRecipientsAsync(recipient, connectionId);
            if (proxy == null)
                return (false);
            await proxy.SendAsync(this._options.Config.PipeActionNotify, message);
            return (true);
        }

        private async Task<IClientProxy> GetRecipientsAsync(DrapoPipeAudienceType recipient, string recipientConnectionId)
        {
            if (recipient == DrapoPipeAudienceType.Connection)
                return (this._hub.Clients.Client(recipientConnectionId));
            string connectionId = this._requestReader.GetPipeHeaderConnectionId();
            if (string.IsNullOrEmpty(connectionId))
                return (null);
            DrapoConnection connection = await _connectionManager.GetAsync(_requestReader.GetDomain() ?? string.Empty, connectionId);
            if (connection == null)
                return (null);
            if (recipient == DrapoPipeAudienceType.Others)
                return (this._hub.Clients.GroupExcept(connection.Domain, new List<string>() { connectionId }));
            else if (recipient == DrapoPipeAudienceType.Me)
                return (this._hub.Clients.Client(connectionId));
            else if (recipient == DrapoPipeAudienceType.Everyone)
                return (this._hub.Clients.Group(connection.Domain));
            return (null);
        }

        public async Task<long> Count()
        {
            return (await _connectionManager.CountAsync(_requestReader.GetDomain() ?? string.Empty));
        }

        public async Task<bool> Identify(long identity)
        {
            string connectionId = this._requestReader.GetPipeHeaderConnectionId();
            if (string.IsNullOrEmpty(connectionId))
                return (false);
            return (await _connectionManager.IdentifyAsync(_requestReader.GetDomain() ?? string.Empty, connectionId, identity));
        }

        public async Task<List<DrapoConnection>> GetConnections()
        {
            return (await _connectionManager.GetAllAsync(_requestReader.GetDomain() ?? string.Empty));
        }

        public async Task<List<DrapoConnection>> GetIdentityConnections(long identity)
        {
            List<DrapoConnection> connections = await this.GetConnections();
            List<DrapoConnection> connectionsIdentity = new List<DrapoConnection>();
            for (int i = connections.Count - 1; i >= 0; i--)
            {
                DrapoConnection connection = connections[i];
                if (connection.Identity == identity)
                    connectionsIdentity.Add(connection);
            }
            return (connectionsIdentity);
        }

        public bool CheckConnections()
        {
            return (_connectionManager.Check());
        }

        public async Task<bool> CheckConnectionsAsync()
        {
            return (await _connectionManager.CheckAsync());
        }
    }
}
