
using Microsoft.Extensions.Hosting;
using Tram34TCMSInterface.Application.Abstractions;
using Tram34TCMSInterface.Domain.Models;
using Tram34TCMSInterface.Infrastructure.RabbitMQ;
using Tram34TCMSInterface.Infrastructure.Services;

namespace Tram34TCMSInterface.Infrastructure.BackgroundServices
{
    public class AnnounceRabbitMQService : BackgroundService
    {
        private readonly IRabbitService rabbitService;
        private readonly DeviceStatusStore deviceStatusStore;

        public AnnounceRabbitMQService(
            IRabbitService rabbitService,
            DeviceStatusStore deviceStatusStore)
        {
            this.rabbitService = rabbitService;
            this.deviceStatusStore = deviceStatusStore;
        }

        protected override async Task ExecuteAsync(
            CancellationToken stoppingToken)
        {
            await rabbitService.ConsumerAsync<List<DeviceStatus>>(
                RabbitMQConstant.RabbitMQHost,
                RabbitMQConstant.ApplicationHealthStatusExchangeName,
                "fanout",
                "HealthAnnounce",
                "",
                ManagementEnum.Live,
                async (messageJson) =>
                {
                    try
                    {
                        deviceStatusStore.Update(messageJson);

                        Console.WriteLine(
                            $"Device statuses updated: {messageJson.Count}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"PUSH CONSUME ERROR: {ex.Message}");
                    }
                });
        }
    }
}
