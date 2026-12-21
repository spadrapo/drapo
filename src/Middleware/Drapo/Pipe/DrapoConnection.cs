using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Text;

namespace Sysphera.Middleware.Drapo.Pipe
{
    public class DrapoConnection
    {
        public string ConnectionId { private set; get; }
        public string Domain { private set; get; }
        // Read back from Redis too (the setter is private), so a connection keeps the time it was created at.
        [JsonProperty]
        public DateTime Start { private set;  get; }
        public long Identity { set; get; }
        public string ContainerId { set; get; }

        public DrapoConnection(string connectionId, string domain, string containerId)
        {
            this.ConnectionId = connectionId;
            this.Domain = domain;
            this.Start = DateTime.Now;
            this.ContainerId = containerId;
        }
    }
}
