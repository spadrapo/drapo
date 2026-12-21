using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace Sysphera.Middleware.Drapo.Pipe
{
    public interface IDrapoConnectionManager
    {
        void Create(string domain, string connectionId, string containerId);
        bool Remove(string domain, string connectionId);
        long Count(string domain);
        DrapoConnection Get(string domain, string connectionId);
        bool Identify(string domain, string connectionId, long identity);
        List<DrapoConnection> GetAll(string domain);
        bool Check();

        // Async versions, used by the hub and the plumber. The defaults call the sync methods,
        // so an implementation written before them keeps working unchanged.
        Task CreateAsync(string domain, string connectionId, string containerId)
        {
            this.Create(domain, connectionId, containerId);
            return (Task.CompletedTask);
        }
        Task<bool> RemoveAsync(string domain, string connectionId)
        {
            return (Task.FromResult(this.Remove(domain, connectionId)));
        }
        Task<long> CountAsync(string domain)
        {
            return (Task.FromResult(this.Count(domain)));
        }
        Task<DrapoConnection> GetAsync(string domain, string connectionId)
        {
            return (Task.FromResult(this.Get(domain, connectionId)));
        }
        Task<bool> IdentifyAsync(string domain, string connectionId, long identity)
        {
            return (Task.FromResult(this.Identify(domain, connectionId, identity)));
        }
        Task<List<DrapoConnection>> GetAllAsync(string domain)
        {
            return (Task.FromResult(this.GetAll(domain)));
        }
        Task<bool> CheckAsync()
        {
            return (Task.FromResult(this.Check()));
        }
    }
}
