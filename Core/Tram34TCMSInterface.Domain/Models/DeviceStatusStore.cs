using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Tram34TCMSInterface.Domain.Models
{
    public class DeviceStatusStore
    {

        private DeviceStatus[] _devices =
            Array.Empty<DeviceStatus>();

        public void Update(List<DeviceStatus> devices)
        {
            var snapshot = devices.ToArray();

            Volatile.Write(ref _devices, snapshot);
        }

        public DeviceStatus[] GetSnapshot()
        {
            return Volatile.Read(ref _devices);
        }
    }

}
