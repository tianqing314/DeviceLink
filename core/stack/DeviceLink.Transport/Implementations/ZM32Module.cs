using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Transport
{
    /// <summary>
    /// 周立功 ZM32模块实现
    /// 支持ZM32系列Zigbee模块的AT指令配置和透明传输
    /// </summary>
    public class ZM32Module : IZigbeeModule, IZigbeeConfigurator
    {
        private readonly ILogger<ZM32Module>? _logger;
        private readonly ZigbeeOptions _options;

        /// <summary>
        /// 初始化ZM32模块
        /// </summary>
        /// <param name="options">Zigbee配置选项</param>
        /// <param name="logger">日志记录器</param>
        public ZM32Module(ZigbeeOptions options, ILogger<ZM32Module>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger;
        }

        /// <inheritdoc/>
        public string Name => "ZM32";

        private async Task EnterCommandModeAsync(IPhysicalTransport transport, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));

            try
            {
                // ZM32进入命令模式：发送"+++"
                var guardTime = Encoding.ASCII.GetBytes("+++");
                await transport.WriteAsync(guardTime, 0, guardTime.Length, ct);
                
                // 等待保护时间
                await Task.Delay(_options.GuardTimeMs, ct);

                // 读取响应
                var response = await ReadResponseAsync(transport, ct);
                if (!response.Contains("OK"))
                {
                    throw new TransportException("ZM32进入命令模式失败：未收到OK响应");
                }

                _logger?.LogInformation("ZM32已进入命令模式");
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                _logger?.LogError(ex, "ZM32进入命令模式失败");
                throw new TransportException($"ZM32进入命令模式失败: {ex.Message}", ex);
            }
        }

        private async Task ExitCommandModeAsync(IPhysicalTransport transport, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));

            try
            {
                // 发送AT+EXIT退出命令模式
                var command = Encoding.ASCII.GetBytes("AT+EXIT\r\n");
                await transport.WriteAsync(command, 0, command.Length, ct);
                
                var response = await ReadResponseAsync(transport, ct);
                if (!response.Contains("OK"))
                {
                    throw new TransportException("ZM32退出命令模式失败");
                }

                _logger?.LogInformation("ZM32已退出命令模式");
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                _logger?.LogError(ex, "ZM32退出命令模式失败");
                throw new TransportException($"ZM32退出命令模式失败: {ex.Message}", ex);
            }
        }

        private async Task ConfigurePanIdAsync(IPhysicalTransport transport, ushort panId, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));

            try
            {
                // ZM32 AT指令格式: AT+PANID=xxxx
                var command = Encoding.ASCII.GetBytes($"AT+PANID={panId:X4}\r\n");
                await transport.WriteAsync(command, 0, command.Length, ct);
                
                var response = await ReadResponseAsync(transport, ct);
                if (!response.Contains("OK"))
                {
                    throw new TransportException($"ZM32配置PAN ID失败: {response}");
                }

                _logger?.LogInformation("ZM32 PAN ID已设置为: {PanId}", panId.ToString("X4"));
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                _logger?.LogError(ex, "ZM32配置PAN ID失败");
                throw new TransportException($"ZM32配置PAN ID失败: {ex.Message}", ex);
            }
        }

        private async Task ConfigureChannelAsync(IPhysicalTransport transport, byte channel, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));

            try
            {
                // ZM32 AT指令格式: AT+CHANNEL=xx
                var command = Encoding.ASCII.GetBytes($"AT+CHANNEL={channel:X2}\r\n");
                await transport.WriteAsync(command, 0, command.Length, ct);
                
                var response = await ReadResponseAsync(transport, ct);
                if (!response.Contains("OK"))
                {
                    throw new TransportException($"ZM32配置信道失败: {response}");
                }

                _logger?.LogInformation("ZM32信道已设置为: {Channel}", channel);
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                _logger?.LogError(ex, "ZM32配置信道失败");
                throw new TransportException($"ZM32配置信道失败: {ex.Message}", ex);
            }
        }

        private async Task ConfigureDestinationAsync(IPhysicalTransport transport, ulong destAddress, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));

            try
            {
                // ZM32 AT指令格式: AT+DESTADDR=xxxxxxxxxxxxxxxx
                var command = Encoding.ASCII.GetBytes($"AT+DESTADDR={destAddress:X16}\r\n");
                await transport.WriteAsync(command, 0, command.Length, ct);
                
                var response = await ReadResponseAsync(transport, ct);
                if (!response.Contains("OK"))
                {
                    throw new TransportException($"ZM32配置目标地址失败: {response}");
                }

                _logger?.LogInformation("ZM32目标地址已设置为: {Address}", destAddress.ToString("X16"));
            }
            catch (Exception ex) when (ex is not TransportException)
            {
                _logger?.LogError(ex, "ZM32配置目标地址失败");
                throw new TransportException($"ZM32配置目标地址失败: {ex.Message}", ex);
            }
        }

        private bool _configured;

        /// <inheritdoc/>
        public async Task ConfigureAsync(IPhysicalTransport transport, CancellationToken ct = default)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            if (_configured) return;

            try
            {
                await EnterCommandModeAsync(transport, ct);

                if (_options.PanId != 0)
                    await ConfigurePanIdAsync(transport, _options.PanId, ct);

                if (_options.Channel != 0)
                    await ConfigureChannelAsync(transport, _options.Channel, ct);

                if (_options.DestinationAddress != 0)
                    await ConfigureDestinationAsync(transport, _options.DestinationAddress, ct);

                if (_options.ModuleType == ZigbeeModuleType.ZM32)
                    await ConfigureZM32Async(transport, ct);

                await ExitCommandModeAsync(transport, ct);

                _configured = true;
                _logger?.LogInformation("ZM32模块配置完成: PanId={PanId}, Channel={Channel}",
                    _options.PanId.ToString("X4"), _options.Channel);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "ZM32模块配置失败");
                throw new TransportException($"ZM32模块配置失败: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 配置ZM32特有参数
        /// </summary>
        private async Task ConfigureZM32Async(IPhysicalTransport transport, CancellationToken ct)
        {
            // 配置目标网络地址
            if (_options.ZM32_TargetNetworkAddress != 0x0000)
            {
                await ConfigureZM32TargetAddressAsync(transport, _options.ZM32_TargetNetworkAddress, ct);
            }

            // 配置发送模式
            if (_options.ZM32_SendMode != 0x01) // 非默认单播模式
            {
                await ConfigureZM32SendModeAsync(transport, _options.ZM32_SendMode, ct);
            }

            // 配置自组网
            if (_options.ZM32_EnableAutoNetwork)
            {
                await ConfigureZM32AutoNetworkAsync(transport, ct);
            }

            _logger?.LogInformation("ZM32特有配置完成: TargetAddr={TargetAddr}, SendMode={SendMode}", 
                _options.ZM32_TargetNetworkAddress.ToString("X4"), _options.ZM32_SendMode.ToString("X2"));
        }

        /// <summary>
        /// 配置ZM32目标网络地址
        /// 协议: DE DF EF D2 + 网络地址(2字节)
        /// </summary>
        private async Task ConfigureZM32TargetAddressAsync(IPhysicalTransport transport, ushort networkAddress, CancellationToken ct)
        {
            var command = new byte[]
            {
                0xDE, 0xDF, 0xEF, // 协议标志
                0xD2,             // 命令标识符：修改目标网络地址
                (byte)(networkAddress >> 8),   // 网络地址高字节
                (byte)(networkAddress & 0xFF)  // 网络地址低字节
            };

            await transport.WriteAsync(command, 0, command.Length, ct);
            await Task.Delay(100, ct); // 等待响应

            // 读取响应
            var response = new byte[6];
            var bytesRead = await transport.ReadAsync(response, 0, response.Length, ct);
            
            if (bytesRead >= 5 && response[3] == 0xD2 && response[4] == 0x00)
            {
                _logger?.LogDebug("ZM32目标网络地址配置成功: {Address}", networkAddress.ToString("X4"));
            }
            else
            {
                _logger?.LogWarning("ZM32目标网络地址配置可能失败: {Response}", BitConverter.ToString(response, 0, bytesRead));
            }
        }

        /// <summary>
        /// 配置ZM32发送模式
        /// 协议: DE DF EF D9 + 发送模式(1字节)
        /// </summary>
        private async Task ConfigureZM32SendModeAsync(IPhysicalTransport transport, byte sendMode, CancellationToken ct)
        {
            var command = new byte[]
            {
                0xDE, 0xDF, 0xEF, // 协议标志
                0xD9,             // 命令标识符：设置发送模式
                sendMode          // 发送模式
            };

            await transport.WriteAsync(command, 0, command.Length, ct);
            await Task.Delay(100, ct); // 等待响应

            // 读取响应
            var response = new byte[5];
            var bytesRead = await transport.ReadAsync(response, 0, response.Length, ct);
            
            if (bytesRead >= 5 && response[3] == 0xD9 && response[4] == 0x00)
            {
                _logger?.LogDebug("ZM32发送模式配置成功: {Mode}", sendMode.ToString("X2"));
            }
            else
            {
                _logger?.LogWarning("ZM32发送模式配置可能失败: {Response}", BitConverter.ToString(response, 0, bytesRead));
            }
        }

        /// <summary>
        /// 配置ZM32自组网功能
        /// 协议: AB BC CD 27 + R/W + 自组网使能 + 设备类型 + AA
        /// </summary>
        private async Task ConfigureZM32AutoNetworkAsync(IPhysicalTransport transport, CancellationToken ct)
        {
            var command = new byte[]
            {
                0xAB, 0xBC, 0xCD, // 协议标志（永久配置）
                0x27,             // 命令标识符：配置自组网
                0x01,             // R/W: 1=写参数
                0x01,             // 自组网使能: 1=普通自组网
                _options.ZM32_DeviceType, // 设备类型
                0xAA              // 帧尾
            };

            await transport.WriteAsync(command, 0, command.Length, ct);
            await Task.Delay(200, ct); // 等待响应

            // 读取响应
            var response = new byte[7];
            var bytesRead = await transport.ReadAsync(response, 0, response.Length, ct);
            
            if (bytesRead >= 7 && response[3] == 0x27 && response[6] == 0x00)
            {
                _logger?.LogDebug("ZM32自组网配置成功: DeviceType={DeviceType}", _options.ZM32_DeviceType);
            }
            else
            {
                _logger?.LogWarning("ZM32自组网配置可能失败: {Response}", BitConverter.ToString(response, 0, bytesRead));
            }
        }

        /// <summary>
        /// 读取串口响应
        /// </summary>
        private async Task<string> ReadResponseAsync(IPhysicalTransport transport, CancellationToken ct)
        {
            var buffer = new byte[1024];
            var response = new StringBuilder();
            var startTime = DateTime.UtcNow;

            while ((DateTime.UtcNow - startTime).TotalMilliseconds < _options.CommandTimeoutMs)
            {
                var bytesRead = await transport.ReadAsync(buffer, 0, buffer.Length, ct);
                if (bytesRead > 0)
                {
                    response.Append(Encoding.ASCII.GetString(buffer, 0, bytesRead));
                    
                    // 检查是否收到完整响应
                    if (response.ToString().Contains("\r\n") || response.ToString().Contains("OK"))
                    {
                        break;
                    }
                }
                await Task.Delay(10, ct);
            }

            return response.ToString().Trim();
        }
    }
}
