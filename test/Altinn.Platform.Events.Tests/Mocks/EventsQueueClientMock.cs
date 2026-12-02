using System.Threading.Tasks;
using Altinn.Platform.Events.Clients.Interfaces;
using Altinn.Platform.Events.Models;

namespace Altinn.Platform.Events.Tests.Mocks
{
    public class EventsQueueClientMock : IEventsQueueClient
    {
        public Task<QueuePostReceipt> EnqueueRegistration(string content)
        {
            return Task.FromResult(new QueuePostReceipt { Success = true });
        }

        public Task<QueuePostReceipt> EnqueueSubscriptionValidation(string content)
        {
            return Task.FromResult(new QueuePostReceipt { Success = true });
        }
    }
}
