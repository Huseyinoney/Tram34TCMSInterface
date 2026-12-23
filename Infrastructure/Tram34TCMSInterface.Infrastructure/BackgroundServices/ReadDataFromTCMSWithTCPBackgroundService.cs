//TEST

using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Tram34TCMSInterface.Application.Features.ReadDataFromTCMSWithTCP;
using Tram34TCMSInterface.Application.Features.SendCoupledDataToCoupleExchangeFromTCMS;
using Tram34TCMSInterface.Application.Features.SendTakoMeterPulseDataToTakoReadExchangeFromTCMS;
using Tram34TCMSInterface.Application.Abstractions.LogService;
using Tram34TCMSInterface.Application.Abstractions.Common;
using Tram34TCMSInterface.Domain.Models;
using Tram34TCMSInterface.Domain.Log;

namespace Tram34TCMSInterface.Infrastructure.BackgroundServices
{
    public class ReadDataFromTCMSWithTCPBackgroundService : BackgroundService
    {
        private readonly IMediator _mediator;
        private readonly IConfiguration _configuration;
        private readonly ILogService _logService;
        private readonly ILogFactory _logFactory;
        private readonly ITrainContext _trainContext;
        private readonly DeviceStatusStore _deviceStatusStore;

        private TcpClient? _client;
        private NetworkStream? _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private const int HEADER_SIZE = 4;
        private const int MAX_MESSAGE = 1500;
        private const byte NEWLINE = (byte)'\n';

        public ReadDataFromTCMSWithTCPBackgroundService(
            IMediator mediator,
            IConfiguration configuration,
            ILogService logService,
            ILogFactory logFactory,
            ITrainContext trainContext,
            DeviceStatusStore deviceStatusStore)
        {
            _mediator = mediator;
            _configuration = configuration;
            _logService = logService;
            _logFactory = logFactory;
            _trainContext = trainContext;
            _deviceStatusStore = deviceStatusStore;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var ip = IPAddress.Parse(_configuration["TCP:Address"] ?? "127.0.0.1");
            var port = int.Parse(_configuration["TCP:SourcePort"] ?? "5000");
            var delay = int.Parse(_configuration["TCP:delayToRabbit"] ?? "5000");

            while (!stoppingToken.IsCancellationRequested)
            {
                Channel<byte[]>? processingChannel = null;
                CancellationTokenSource? cts = null;

                try
                {
                    if (Convert.ToBoolean(_configuration["LogStatus:Event"]) && _trainContext.TrainId != null)
                    {
                        _ = _logService.SendLogAsync<EventLog>(_logFactory.CreateEventLog("733 - [TCP] Connecting...", _configuration["Log:TCMSSource"], _configuration["Log:TCMSSource"]));
                    }

                    Console.WriteLine("[TCP] Connecting...");
                    _client = new TcpClient(AddressFamily.InterNetwork);
                    _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

                    await _client.ConnectAsync(ip, port, stoppingToken);
                    _stream = _client.GetStream();

                    processingChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(200)
                    {
                        FullMode = BoundedChannelFullMode.Wait,
                        SingleReader = true,
                        SingleWriter = true
                    });

                    if (Convert.ToBoolean(_configuration["LogStatus:Event"]) && _trainContext.TrainId != null)
                    {
                        _ = _logService.SendLogAsync<EventLog>(_logFactory.CreateEventLog("734 - [TCP] Connected", _configuration["Log:TCMSSource"], _configuration["Log:TCMSSource"]));
                    }

                    Console.WriteLine("[TCP] Connected");

                    cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

                    var processorTask = ProcessChannelAsync(processingChannel, cts.Token);
                    var readTask = HandleReadAsync(_stream, processingChannel, cts.Token);
                    var writeTask = HandleWriteAsync(_stream, cts.Token);

                    var completedTask = await Task.WhenAny(readTask, writeTask);
                    //if (completedTask.IsFaulted)
                    //{
                    //    Console.WriteLine($"[TCP] Task failed: {completedTask.Exception?.Flatten().InnerException?.Message}");
                    //}


                    Console.WriteLine(
    $"COMPLETED={(completedTask == readTask ? "READ" : "WRITE")} " +
    $"ReadStatus={readTask.Status} " +
    $"WriteStatus={writeTask.Status}");

                    if (completedTask.IsFaulted)
                    {
                        Console.WriteLine(
                            $"TASK ERROR = {completedTask.Exception?.Flatten().InnerException}");
                    }

                    cts.Cancel();
                    processingChannel.Writer.TryComplete();

                    await Task.WhenAll(
                        readTask.ContinueWith(_ => { }),
                        writeTask.ContinueWith(_ => { }),
                        processorTask.ContinueWith(_ => { })
                    );
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[TCP][ERROR] {ex.Message}");
                }
                finally
                {
                    Cleanup();
                    cts?.Dispose();

                    if (!stoppingToken.IsCancellationRequested)
                    {
                        if (Convert.ToBoolean(_configuration["LogStatus:Event"]) && _trainContext.TrainId != null)
                        {
                            _ = _logService.SendLogAsync<EventLog>(_logFactory.CreateEventLog($"735 - [TCP] Reconnecting in {delay} ms...", _configuration["Log:TCMSSource"], _configuration["Log:TCMSSource"]));
                        }

                        Console.WriteLine($"[TCP] Reconnecting in {delay} ms...");
                        await Task.Delay(delay, stoppingToken);
                    }
                }
            }
        }

        private async Task HandleReadAsync(NetworkStream stream, Channel<byte[]> channel, CancellationToken token)
        {
            try
            {
                Console.WriteLine("[TCP][READ] Started");

                var buffer = new List<byte>(8192);
                var temp = new byte[2048];

                while (!token.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(temp, token);
                    if (read == 0)
                        throw new IOException("TCP connection closed by remote peer.");

                    buffer.AddRange(temp.AsSpan(0, read).ToArray());

                    while (TryExtractFrame(buffer, out var payload))
                    {
                        await channel.Writer.WriteAsync(payload, token);
                    }
                }
            }
            finally
            {
                Console.WriteLine(
            $"READ EXIT {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }


        }

        private bool TryExtractFrame(List<byte> buffer, out byte[]? payload)
        {
            payload = null;

            if (buffer.Count < HEADER_SIZE)
                return false;

            int len = BinaryPrimitives.ReadInt32BigEndian(CollectionsMarshal.AsSpan(buffer).Slice(0, HEADER_SIZE));

            if (len <= 0 || len > MAX_MESSAGE)
            {
                buffer.RemoveAt(0);
                return false;
            }

            int total = HEADER_SIZE + len + 1;

            if (buffer.Count < total)
                return false;

            if (buffer[HEADER_SIZE + len] != NEWLINE)
            {
                if (Convert.ToBoolean(_configuration["LogStatus:Error"]) && _trainContext.TrainId != null)
                {
                    _ = _logService.SendLogAsync<ErrorLog>(_logFactory.CreateErrorLog("762 - Paket sonunda \\n bulunamadı. Resync ediliyor.", _configuration["Log:TCMSSource"], _configuration["Log:TCMSSource"]));
                }

                buffer.RemoveRange(0, HEADER_SIZE);
                return false;
            }

            payload = buffer.GetRange(HEADER_SIZE, len).ToArray();
            buffer.RemoveRange(0, total);
            return true;
        }

        private async Task ProcessChannelAsync(Channel<byte[]> channel, CancellationToken token)
        {
            await foreach (var payload in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                await SafeProcessAsync(payload, _client?.Client.RemoteEndPoint as IPEndPoint, token);
            }
        }

        private async Task SafeProcessAsync(byte[] jsonBytes, IPEndPoint? remote, CancellationToken token)
        {
            try
            {
                await ProcessAsync(jsonBytes, remote, token);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PROCESS][ERROR] {ex.Message}");
            }
        }

        private async Task ProcessAsync(byte[] jsonBytes, IPEndPoint? remote, CancellationToken token)
        {
            JsonDocumentFormatUDP.TrainData? data;
            try
            {
                data = JsonSerializer.Deserialize<JsonDocumentFormatUDP.TrainData>(
                    jsonBytes,
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                    });
            }
            catch
            {
                if (Convert.ToBoolean(_configuration["LogStatus:Error"]) && _trainContext.TrainId != null)
                {
                    _ = _logService.SendLogAsync<ErrorLog>(_logFactory.CreateErrorLog("763 - [PROCESS] JSON parse sırasında hata oluştu", _configuration["Log:TCMSSource"], _configuration["Log:TCMSSource"]));
                }
                Console.WriteLine("[PROCESS] JSON parse failed");
                return;
            }

            if (data == null) return;

            var result = await _mediator.Send(new ReadDataFromTCMSWithTCPCommand
            {
                DataBytes = jsonBytes,
                RemoteEndPoint = remote
            }, token);

            if (result == null) return;

            var task1 = _mediator.Send(new SendCoupledDataToCoupleExchangeFromTCMSCommand { trainData = result }, token);
            var task2 = _mediator.Send(new SendTakoMeterPulseDataToTakoReadExchangeFromTCMSCommand { trainData = result }, token);

            await Task.WhenAll(task1, task2);
        }

        private static string? GetHostIp() => Environment.GetEnvironmentVariable("HOST_IPV4");

        private async Task HandleWriteAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            Console.WriteLine("[TCP][WRITE] Started");
            try
            {
                uint heartbeat = 0;
                var ip = GetHostIp();

                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        //var now = DateTime.UtcNow;
                        //var outgoingData = new
                        //{
                        //    TimeStamp = now.ToString("yyyy-MM-ddTHH:mm:ss"),
                        //    vDate = now.ToString("yyyy-MM-dd"),
                        //    vTime = now.ToString("HH:mm:ss"),
                        //    IP = ip,
                        //    Heartbeat = heartbeat++,
                        //    YBS_Announcement_State = true,
                        //    YBS_Intercom_State = true,
                        //    YBS_Intercom_1 = false,
                        //    YBS_Intercom_2 = false,
                        //    YBS_Intercom_3 = false,
                        //    YBS_Intercom_4 = false,
                        //    YBS_Intercom_5 = false,
                        //    YBS_Intercom_6 = false,
                        //    YBS_Intercom_7 = false,
                        //    YBS_Intercom_8 = false
                        //};

                        var devices = _deviceStatusStore.GetSnapshot();
                        var now = DateTime.UtcNow;
                        bool GetStatus(string name)
                        {
                            return devices.Any(d =>
                                d.Name == name && d.Status == 1);
                        }

                        bool intercomState = Enumerable.Range(1, 8)
                            .All(i => GetStatus($"Intercom {i}"));

                        bool announcementState = GetStatus("Amp 1");

                        var outgoingData = new
                        {
                            TimeStamp = now.ToString("yyyy-MM-ddTHH:mm:ss"),
                            vDate = now.ToString("yyyy-MM-dd"),
                            vTime = now.ToString("HH:mm:ss"),
                            IP = ip,
                            Heartbeat = heartbeat++,

                            YBS_Announcement_State = announcementState,
                            YBS_Intercom_State = intercomState,

                            YBS_Intercom_1 = GetStatus("Intercom 1"),
                            YBS_Intercom_2 = GetStatus("Intercom 2"),
                            YBS_Intercom_3 = GetStatus("Intercom 3"),
                            YBS_Intercom_4 = GetStatus("Intercom 4"),
                            YBS_Intercom_5 = GetStatus("Intercom 5"),
                            YBS_Intercom_6 = GetStatus("Intercom 6"),
                            YBS_Intercom_7 = GetStatus("Intercom 7"),
                            YBS_Intercom_8 = GetStatus("Intercom 8")
                        };


                        string json = JsonSerializer.Serialize(outgoingData);
                        byte[] body = Encoding.UTF8.GetBytes(json);
                        byte[] packet = new byte[HEADER_SIZE + body.Length + 1];

                        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, HEADER_SIZE), body.Length);
                        Buffer.BlockCopy(body, 0, packet, HEADER_SIZE, body.Length);
                        packet[^1] = NEWLINE;

                        await _writeLock.WaitAsync(cancellationToken);
                        try
                        {
                            await stream.WriteAsync(packet, cancellationToken);
                            await stream.FlushAsync(cancellationToken);
                        }
                        finally
                        {
                            _writeLock.Release();
                        }

                        await Task.Delay(500, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[TCP][WRITE][ERROR] {ex.Message}");
                        throw;
                    }
                }
            }
            finally
            {
                Console.WriteLine(
          $"[TCP][WRITE] EXIT {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }
        }

        private void Cleanup()
        {
            try { _stream?.Dispose(); } catch { }
            try { _client?.Dispose(); } catch { }
            _stream = null;
            _client = null;
        }
    }
}