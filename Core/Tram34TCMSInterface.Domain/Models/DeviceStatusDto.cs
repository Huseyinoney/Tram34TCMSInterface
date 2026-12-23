namespace Tram34TCMSInterface.Domain.Models
{
    public class DeviceStatus
    {
        public string DeviceId { get; set; }
        public string Name { get; set; }
        public int Status { get; set; }
        public DateTime UpdatedTime { get; set; } = DateTime.Now;
    }
}