using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace DeviceLink.Transport
{
    /// <summary>
    /// Zigbee传输层实现 —— 封装串口传输和Zigbee模块配置
    /// 支持XBee、CC2530、ZM32等不同厂商的Zigbee模块
    /// </summary>
    public class ZigbeeTransport : IPhysicalTransport
    {
        private readonly SerialPortTransport _serialPort;
        private readonly IZigbeeModule _module;
        private readonly ZigbeeOptions _options;
        private readonly ILogger<ZigbeeTransport>? _logger;

        /// <summary>
        /// 初始化Zigbee传输层
        /// </summary>
        /// <param name="options">Zigbee配置选项</param>
        /// <param name="logger">日志记录器</param>
        public ZigbeeTransport(ZigbeeOptions options, ILogger<ZigbeeTransport>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _logger = logger;

            // 创建串口传输层
            _serialPort = new SerialPortTransport(options);

            // 根据模块类型创建对应的模块实例
            _module = CreateModule(options.ModuleType);
        }

        /// <summary>
        /// 初始化Zigbee传输层（使用自定义模块）
        /// </summary>
        /// <param name="options">Zigbee配置选项</param>
        /// <param name="module">自定义Zigbee模块实例</param>
        /// <param name="logger">日志记录器</param>
        public ZigbeeTransport(ZigbeeOptions options, IZigbeeModule module, ILogger<ZigbeeTransport>? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _module = module ?? throw new ArgumentNullException(nameof(module));
            _logger = logger;

            // 创建串口传输层
            _serialPort = new SerialPortTransport(options);
        }

        /// <inheritdoc/>
        public string Name => $"Zigbee({_module.Name}):{_options.PortName}";

        /// <inheritdoc/>
        public bool IsOpen => _serialPort.IsOpen;

        /// <inheritdoc/>
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            try
            {
                // 1. 打开串口连接
                await _serialPort.ConnectAsync(ct);
                _logger?.LogInformation("Zigbee串口 {PortName} 已连接", _options.PortName);

                // 2. 模块配置交给模块配置器（L1 只负责串口字节传输）
                if (_module is IZigbeeConfigurator configurator)
                    await configurator.ConfigureAsync(_serialPort, ct);

                _logger?.LogInformation("Zigbee模块 {ModuleName} 已连接并配置完成", _module.Name);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Zigbee连接失败");
                throw new TransportException($"Zigbee连接失败: {ex.Message}", ex);
            }
        }

        /// <inheritdoc/>
        public async Task CloseAsync()
        {
            try
            {
                await _serialPort.CloseAsync();
                _logger?.LogInformation("Zigbee连接已关闭");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "关闭Zigbee连接时发生异常");
            }
        }

        /// <inheritdoc/>
        public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            return _serialPort.ReadAsync(buffer, offset, count, ct);
        }

        /// <inheritdoc/>
        public Task WriteAsync(byte[] data, int offset, int count, CancellationToken ct = default)
        {
            // L1 只搬运字节；模块数据帧封装属于 L2 帧策略职责
            return _serialPort.WriteAsync(data, offset, count, ct);
        }

        /// <inheritdoc/>
        public Task ClearReceiveBufferAsync(CancellationToken ct = default)
        {
            return _serialPort.ClearReceiveBufferAsync(ct);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            CloseAsync().Wait();
            _serialPort.Dispose();
        }

        /// <summary>
        /// 根据模块类型创建模块实例
        /// </summary>
        private IZigbeeModule CreateModule(ZigbeeModuleType moduleType)
        {
            return moduleType switch
            {
                ZigbeeModuleType.ZM32 => new ZM32Module(_options),
                _ => throw new NotSupportedException($"不支持的Zigbee模块类型: {moduleType}")
            };
        }
    }
}
