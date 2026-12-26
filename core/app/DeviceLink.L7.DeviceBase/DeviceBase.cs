using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeviceLink.DataLink;
using DeviceLink.Pipeline;
using DeviceLink.Protocol;
using DeviceLink.Session;
using DeviceLink.Transport;
using System.IO.Ports;
using DeviceLink.Requests;

namespace DeviceLink.DeviceBase
{
    /// <summary>
    /// 设备基类 —— 框架唯一提供给设备层的基类。
    ///
    /// 提供：
    /// · SendAsync / SendForResultAsync — 发命令、收响应
    /// · 自动错误检查（通过 IProtocolCodec.IsErrorResponse）
    /// · 日志记录（设备名 + 操作名）
    /// · 通过 CommunicationPipelineBuilder 组装完整 OSI 通信栈
    ///
    /// 不提供（也不该提供）：
    /// · 任何业务接口（压力、温度、校准等——这些都是设备类自己的事）
    /// · 写类命令的自动重试（写命令重复执行可能改变设备状态，必须由设备类显式处理）
    ///
    /// 关于重试的归属：
    /// · <b>应用层事务重试</b>由本类统一提供（<see cref="RetryOptions"/>）：只对
    ///   <see cref="CommandKind.Read"/> 幂等读生效，覆盖"响应超时 / 坏帧 / 响应内容无效"；
    ///   子类常规读命令直接调用 <see cref="SendForResultAsync{T}"/> 即可，无需自己写重试循环；
    /// · <b>确定未送达时的安全重连重发</b>由管道中的 <c>RequestScheduler</c> 负责；
    /// · 需要在原始帧通道上重试的设备类可使用 <see cref="ExecuteWithRetryAsync{T}"/>。
    ///
    /// <b>帧策略不再由本类决定</b>：过去这里用 <c>switch (codec)</c> 硬编码映射，
    /// 漏映射就静默退化成"分隔符 \0"，SCPI 与 Modbus TCP 都因此长期工作在错误的帧策略上。
    /// 现在统一交给 <see cref="ProtocolRegistry"/>；需要完全接管装配时使用
    /// <see cref="DeviceCommSettings"/>（重写 <c>CreatePipeline</c>）或直接注入管道。
    /// </summary>
    public abstract class DeviceBase : IDisposable, IAsyncDisposable
    {
        private bool _disposed;
        private readonly RequestScheduler? _scheduler;
        private readonly IConnectionStateSource? _connectionSource;
        private bool _hadConnected;

        /// <summary>通信管道（封装完整的 OSI 链路）</summary>
        protected CommunicationPipeline Pipeline { get; }

        /// <summary>请求通道（框架 RequestScheduler 或协议会话 MqttSession，从 Pipeline 中提取）</summary>
        protected IRequestChannel RequestChannel => Pipeline.RequestChannel;

        /// <summary>协议编解码器</summary>
        protected IProtocolCodec Codec { get; }

        /// <summary>
        /// 链路层的原始帧通道（当前链路不支持时为 null）。
        ///
        /// 用于"帧由设备侧完全掌控"的协议：设备只决定"什么算一帧"，
        /// 读循环、超时、累积、串行化仍归 L2。设备层因此<b>不需要</b>触碰
        /// <c>IPhysicalTransport</c>，也不会再越级访问 <see cref="CommunicationPipeline"/> 的内部件。
        /// </summary>
        protected IRawFrameChannel? RawFrameChannel => Pipeline.DataLink as IRawFrameChannel;

        /// <summary>设备名称，如 "DPSEX"、"DPG"</summary>
        public string Name { get; set; }

        /// <summary>
        /// 应用层读事务重试配置。默认 3 次尝试、间隔 500ms，仅对幂等读命令生效。
        /// 可通过 <see cref="DeviceCommSettings.RetryOptions"/> 在构建设备时注入。
        /// </summary>
        public RetryOptions RetryOptions { get; set; } = new RetryOptions();

        /// <summary>
        /// 应用层请求调度配置（重连/请求超时等）。使用 <see cref="RequestScheduler"/> 时非 null，
        /// 使用协议会话（如 MQTT）时为 null。可在设备构造后调整，对后续请求生效。
        /// </summary>
        public RequestSchedulerOptions? RequestSchedulerOptions
            => (Pipeline.RequestChannel as RequestScheduler)?.Options;

        /// <summary>
        /// 用现成的通信管道初始化设备（高级用法：自定义栈、测试替身）。
        /// </summary>
        /// <param name="pipeline">已装配的通信管道</param>
        /// <param name="codec">协议编解码器（应与管道中的一致）</param>
        protected DeviceBase(CommunicationPipeline pipeline, IProtocolCodec codec)
        {
            Pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
            Codec = codec ?? throw new ArgumentNullException(nameof(codec));
            Name = GetType().Name;
            ConstructDefaultInfo();

            // 调度器路径：把设备层的功能校验探针挂到调度器上，
            // 供 OpenAsync 的 Verifying 校验与健康监测（心跳）复用；
            // 探针委托在真正调用时才执行虚方法，因此构造期使用委托是安全的。
            _scheduler = Pipeline.RequestChannel as RequestScheduler;
            if (_scheduler != null)
                _scheduler.ProbeAsync = ct => VerifyConnectionAsync(ct);

            // 连接状态契约：由请求通道自行实现（RequestScheduler / MqttSession 等），
            // 设备基类只面向 IConnectionStateSource 订阅，不再依赖具体通道类型。
            _connectionSource = Pipeline.RequestChannel as IConnectionStateSource;
            if (_connectionSource != null)
                _connectionSource.ConnectionStateChanged += OnConnectionStateChanged;
        }

        /// <summary>
        /// 初始化设备基类（基础构造函数，直接注入请求通道）
        /// 适用于测试、MQTT 等场景，不需要完整物理/链路层。
        /// 显式注入请求通道时框架不会创建 <see cref="RequestScheduler"/>。
        /// </summary>
        /// <param name="requestChannel">请求通道</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(IRequestChannel requestChannel, IProtocolCodec codec)
            : this(new CommunicationPipelineBuilder()
                    .UseRequestChannel(requestChannel ?? throw new ArgumentNullException(nameof(requestChannel)))
                    .UseProtocol(codec ?? throw new ArgumentNullException(nameof(codec)))
                    .Build(),
                codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（串口通信，完整参数）
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="baudRate">波特率</param>
        /// <param name="dataBits">数据位</param>
        /// <param name="stopBits">停止位</param>
        /// <param name="parity">校验位</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(
            string portName,
            int baudRate,
            int dataBits,
            StopBits stopBits,
            Parity parity,
            IProtocolCodec codec)
            : this(CreateSerialSettings(portName, baudRate, dataBits, stopBits, parity,
                    frameStrategy: null, delimiter: null, dataLinkOptions: null),
                codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（串口通信，自定义帧策略）
        /// 适用于 Modbus RTU 等需要特定帧格式的协议
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="baudRate">波特率</param>
        /// <param name="dataBits">数据位</param>
        /// <param name="stopBits">停止位</param>
        /// <param name="parity">校验位</param>
        /// <param name="codec">协议编解码器</param>
        /// <param name="frameStrategy">帧策略（如 ModbusRtuFrameStrategy）</param>
        /// <param name="dataLinkOptions">数据链路配置选项（控制超时等），null 使用默认值</param>
        protected DeviceBase(
            string portName,
            int baudRate,
            int dataBits,
            StopBits stopBits,
            Parity parity,
            IProtocolCodec codec,
            IFrameStrategy frameStrategy,
            DataLinkOptions? dataLinkOptions = null)
            : this(CreateSerialSettings(portName, baudRate, dataBits, stopBits, parity,
                    frameStrategy, delimiter: null, dataLinkOptions),
                codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（串口通信，带自定义帧分隔符）
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="baudRate">波特率</param>
        /// <param name="dataBits">数据位</param>
        /// <param name="stopBits">停止位</param>
        /// <param name="parity">校验位</param>
        /// <param name="codec">协议编解码器</param>
        /// <param name="delimiter">帧分隔符，null 或不适用时按协议自动推导</param>
        /// <param name="dataLinkOptions">数据链路配置选项（控制超时等），null 使用默认值</param>
        protected DeviceBase(
            string portName,
            int baudRate,
            int dataBits,
            StopBits stopBits,
            Parity parity,
            IProtocolCodec codec,
            byte[]? delimiter,
            DataLinkOptions? dataLinkOptions = null)
            : this(CreateSerialSettings(portName, baudRate, dataBits, stopBits, parity,
                    frameStrategy: null, delimiter, dataLinkOptions),
                codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（串口通信，使用默认配置：9600,8,1,None）
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(string portName, IProtocolCodec codec)
            : this(portName, 9600, 8, StopBits.One, Parity.None, codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（串口通信，默认串口参数 + 自定义帧策略）
        /// </summary>
        /// <param name="portName">串口名称</param>
        /// <param name="codec">协议编解码器</param>
        /// <param name="frameStrategy">帧策略</param>
        protected DeviceBase(string portName, IProtocolCodec codec, IFrameStrategy frameStrategy)
            : this(portName, 9600, 8, StopBits.One, Parity.None, codec, frameStrategy)
        {
        }

        /// <summary>
        /// 初始化设备基类（TCP通信，帧策略按协议自动推导）
        /// </summary>
        /// <param name="ipAddress">IP地址</param>
        /// <param name="port">端口号</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(IPAddress ipAddress, int port, IProtocolCodec codec)
            : this(CreateTcpSettings(ipAddress, port, frameStrategy: null), codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（TCP通信，自定义帧策略）
        /// </summary>
        /// <param name="ipAddress">IP地址</param>
        /// <param name="port">端口号</param>
        /// <param name="codec">协议编解码器</param>
        /// <param name="frameStrategy">帧策略（如 ModbusRtuFrameStrategy）</param>
        protected DeviceBase(IPAddress ipAddress, int port, IProtocolCodec codec, IFrameStrategy frameStrategy)
            : this(CreateTcpSettings(ipAddress, port, frameStrategy), codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（蓝牙通信）
        /// </summary>
        /// <param name="bluetoothOptions">蓝牙配置选项</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(BluetoothOptions bluetoothOptions, IProtocolCodec codec)
            : this(new BluetoothSettings
                {
                    BluetoothOptions = bluetoothOptions ?? throw new ArgumentNullException(nameof(bluetoothOptions))
                },
                codec)
        {
        }

        /// <summary>
        /// 初始化设备基类（通信设置实例）
        /// </summary>
        /// <param name="settings">通信配置</param>
        /// <param name="codec">协议编解码器</param>
        protected DeviceBase(DeviceCommSettings settings, IProtocolCodec codec)
            : this((settings ?? throw new ArgumentNullException(nameof(settings))).CreatePipeline(codec), codec)
        {
            RetryOptions = settings.RetryOptions;
        }

        /// <summary>
        /// 初始化设备基类（通信设置实例，自定义帧策略）
        /// </summary>
        /// <param name="settings">通信配置</param>
        /// <param name="codec">协议编解码器</param>
        /// <param name="frameStrategy">帧策略（如 ModbusRtuFrameStrategy）</param>
        protected DeviceBase(DeviceCommSettings settings, IProtocolCodec codec, IFrameStrategy frameStrategy)
            : this(ApplyFrameStrategy(settings, frameStrategy).CreatePipeline(codec), codec)
        {
            RetryOptions = settings.RetryOptions;
        }

        // ───────────────────────── 装配辅助 ─────────────────────────

        /// <summary>
        /// 旧串口构造统一转成 <see cref="SerialPortSettings"/> 的旧版预设：
        /// 保持历史行为（DTR/RTS 启用、链路超时默认 5000/50），并让装配只走配置类这一条路径。
        /// 预设定义集中在 <see cref="SerialPortSettings.CreateLegacy"/>，此处不再重复赋值。
        /// </summary>
        private static SerialPortSettings CreateSerialSettings(
            string portName,
            int baudRate,
            int dataBits,
            StopBits stopBits,
            Parity parity,
            IFrameStrategy? frameStrategy,
            byte[]? delimiter,
            DataLinkOptions? dataLinkOptions)
        {
            return SerialPortSettings.CreateLegacy(
                portName, baudRate, dataBits, stopBits, parity,
                frameStrategy, delimiter, dataLinkOptions);
        }

        /// <summary>
        /// 旧 TCP 构造统一转成 <see cref="TcpSettings"/>：未指定帧策略时交给协议推导。
        /// </summary>
        private static TcpSettings CreateTcpSettings(IPAddress ipAddress, int port, IFrameStrategy? frameStrategy)
        {
            return new TcpSettings(ipAddress ?? throw new ArgumentNullException(nameof(ipAddress)), port)
            {
                FrameStrategy = frameStrategy,
                Delimiter = Array.Empty<byte>()
            };
        }

        private static DeviceCommSettings ApplyFrameStrategy(
            DeviceCommSettings settings, IFrameStrategy frameStrategy)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (frameStrategy == null) throw new ArgumentNullException(nameof(frameStrategy));

            // 由配置对象自己决定是否接受显式帧策略：内置配置保存到 FrameStrategy，
            // 自定义配置（如回环测试配置）可默认忽略，不再按具体配置类型硬编码 switch。
            settings.SetFrameStrategy(frameStrategy);
            return settings;
        }

        // ───────────────────────── 公共能力 ─────────────────────────

        /// <summary>设备是否已连接</summary>
        public bool IsOpen => RequestChannel.IsOpen;

        /// <summary>
        /// 通信日志记录器（默认适配既有 HTML 文件日志）。
        /// 可在构造后替换为自定义 <see cref="ICommunicationLogger"/> 实现，实现日志注入化。
        /// </summary>
        public ICommunicationLogger CommunicationLogger { get; set; } = HtmlFileCommunicationLogger.Instance;

        /// <summary>
        /// 当前连接状态（由请求通道的 <see cref="IConnectionStateSource"/> 提供，如 <see cref="RequestScheduler"/> 或 MQTT 会话；
        /// 通道未实现时返回 <see cref="ConnectionState.Disconnected"/>）。
        /// </summary>
        public ConnectionState ConnectionState
            => _connectionSource?.State ?? ConnectionState.Disconnected;

        /// <summary>连接状态迁移事件（来自底层 <see cref="RequestScheduler"/>）。</summary>
        public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

        /// <summary>
        /// 设备功能校验探针。默认返回 true（不校验，保持旧行为）。
        ///
        /// 设备类可重写为发送一条只读、幂等、无副作用的协议指令（例如读版本/序列号），
        /// 并在规定超时内收到合法响应即返回 true。建议使用 <see cref="SendProbeAsync"/>
        /// 以保证单次尝试、不叠加 <see cref="RetryOptions"/> 的重试放大。
        ///
        /// 该方法会被调度器在 OpenAsync、自动重连与心跳中调用，调用时不持有调度器锁，
        /// 因此可以正常通过 <see cref="SendAsync"/> 等发送方法访问设备。
        /// </summary>
        /// <param name="ct">取消令牌</param>
        /// <returns>true 表示设备功能可用</returns>
        protected virtual Task<bool> VerifyConnectionAsync(CancellationToken ct)
            => Task.FromResult(true);

        /// <summary>
        /// 重连后的上下文恢复钩子。仅当连接曾成功建立过、之后又因断链/健康检查失败自动重连成功时调用一次。
        ///
        /// 用于重新下发掉电或重连后丢失的设备配置（如 PS02 的 OWI 模式、只在 RAM 中的设置等）。
        /// 调用时连接已处于 Connected 状态，可正常通过发送方法访问设备；异常会被记录，不会影响连接状态。
        /// </summary>
        /// <param name="ct">取消令牌</param>
        /// <returns>恢复操作任务</returns>
        protected virtual Task OnReconnectedAsync(CancellationToken ct)
            => Task.CompletedTask;

        /// <summary>
        /// 发送功能校验探针：单次尝试（不经过 <see cref="SendForResultAsync{T}"/> 的重试循环）+
        /// 独立超时。探针超时/通信异常/设备错误响应返回 false；调用方取消原样抛出。
        /// </summary>
        /// <param name="command">探针命令（只读、幂等、无副作用）</param>
        /// <param name="isValid">可选的响应校验（null 表示收到合法且非错误响应即通过）</param>
        /// <param name="timeoutMs">探针超时（毫秒），小于等于 0 表示不单独设置超时</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>true 表示探针通过</returns>
        protected async Task<bool> SendProbeAsync(
            Command command,
            Func<byte[], bool>? isValid,
            int timeoutMs,
            CancellationToken ct)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeoutMs > 0)
                timeoutCts.CancelAfter(timeoutMs);

            try
            {
                var response = await SendAsync(command, timeoutCts.Token).ConfigureAwait(false);
                return isValid?.Invoke(response) ?? true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 调用方取消：不吞掉
                throw;
            }
            catch (OperationCanceledException)
            {
                // 探针超时
                return false;
            }
            catch (DeviceException)
            {
                // 设备协议错误响应 / 响应校验或解码失败：设备不处于可服务状态
                return false;
            }
            catch (RequestException)
            {
                // 断链 / 超时 / 坏帧
                return false;
            }
        }

        /// <summary>打开设备连接</summary>
        public virtual async Task OpenAsync(CancellationToken ct = default)
        {
            await RequestChannel.OpenAsync(ct).ConfigureAwait(false);

            // 使用调度器时，功能校验由其 OpenAsync 内的 Verifying 状态完成；
            // 其他请求通道（如 MQTT 会话）在此处补做一次功能校验。
            if (_scheduler == null)
            {
                bool verified;
                try
                {
                    verified = await VerifyConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await RequestChannel.CloseAsync().ConfigureAwait(false);
                    throw;
                }

                if (!verified)
                {
                    await RequestChannel.CloseAsync().ConfigureAwait(false);
                    throw new RequestConnectionException("连接已建立但设备功能校验失败");
                }
            }

            CommunicationLogger.LogInfo(Name, "设备已打开");
        }

        /// <summary>关闭设备连接</summary>
        public virtual async Task CloseAsync()
        {
            await RequestChannel.CloseAsync().ConfigureAwait(false);
            _hadConnected = false;
            CommunicationLogger.LogInfo(Name, "设备已关闭");
        }

        /// <summary>转发请求通道的连接状态事件，并在重连成功时触发 <see cref="OnReconnectedAsync"/>。</summary>
        private void OnConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e)
        {
            var handlers = ConnectionStateChanged;
            if (handlers != null)
            {
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler<ConnectionStateChangedEventArgs>)d)(this, e);
                    }
                    catch (Exception ex)
                    {
                        CommunicationLogger.LogError(Name, "ConnectionStateChanged 处理器异常（已忽略）", ex);
                    }
                }
            }

            if (e.Current != ConnectionState.Connected) return;

            if (_hadConnected)
            {
                // 使用 Task.Run 脱离调度器事件调用栈，避免与调度器内部锁产生同步耦合
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await OnReconnectedAsync(CancellationToken.None).ConfigureAwait(false);
                        CommunicationLogger.LogInfo(Name, "重连后上下文恢复完成");
                    }
                    catch (Exception ex)
                    {
                        CommunicationLogger.LogError(Name, "重连后上下文恢复失败", ex);
                    }
                });
            }
            else
            {
                _hadConnected = true;
            }
        }

        /// <summary>发送前扩展钩子（用于设备级诊断/旁路日志，不改变收发流程）。</summary>
        /// <param name="command">逻辑命令</param>
        /// <param name="request">已编码的请求字节</param>
        protected virtual void OnBeforeSend(Command command, byte[] request) { }

        /// <summary>收到响应后的扩展钩子（校验/日志用；业务解码在 SendForResultAsync 中完成）。</summary>
        /// <param name="command">逻辑命令</param>
        /// <param name="response">已通过协议错误检测的响应</param>
        protected virtual void OnAfterReceive(Command command, byte[] response) { }

        /// <summary>发送失败时的扩展钩子。</summary>
        /// <param name="command">逻辑命令</param>
        /// <param name="exception">失败异常</param>
        protected virtual void OnSendFailed(Command command, Exception exception) { }

        /// <summary>
        /// 发送命令并接收响应（不做业务解析，返回原始字节）。
        /// 适合需要在外部做自定义解析的场景。
        /// </summary>
        /// <param name="command">逻辑命令</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>原始响应数据</returns>
        protected virtual async Task<byte[]> SendAsync(
            Command command,
            CancellationToken ct = default)
        {
            var request = Codec.Encode(command);

            CommunicationLogger.LogSend(Name, command.Id, command.Kind.ToString(),
                ToLogText(Codec, request), request);
            OnBeforeSend(command, request);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            byte[] response;
            try
            {
                response = await RequestChannel.SendAndReceiveAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CommunicationLogger.LogError(Name, $"发送命令 [{command.Id}] 失败", ex);
                OnSendFailed(command, ex);
                throw;
            }
            finally
            {
                sw.Stop();
            }

            CommunicationLogger.LogReceive(Name, sw.ElapsedMilliseconds, response,
                ToLogText(Codec, response));

            if (Codec is IProtocolResponseValidator validator &&
                !validator.ValidateResponse(response, out var invalidReason))
            {
                CommunicationLogger.LogError(Name, $"响应校验失败: {invalidReason}");
                throw new DeviceDecodeException($"响应校验失败: {invalidReason}");
            }

            if (Codec.IsErrorResponse(response, out var errMsg))
            {
                CommunicationLogger.LogError(Name, $"设备返回错误: {errMsg}");
                throw new DeviceProtocolException($"设备错误: {errMsg}");
            }

            OnAfterReceive(command, response);
            return response;
        }

        /// <summary>
        /// 发送命令并返回带业务数据的操作结果。
        ///
        /// 对 <see cref="CommandKind.Read"/> 幂等读命令自动执行应用层事务重试：
        /// · 通信层失败（<see cref="RequestException"/>：超时 / 坏帧 / 连接异常）；
        /// · 响应解析失败（解码器抛出的异常）；
        /// 写命令与单向命令<b>不会</b>自动重试，失败直接向上抛出。
        /// 重试次数与间隔由 <see cref="RetryOptions"/> 控制；取消令牌触发的异常不重试。
        /// </summary>
        /// <typeparam name="T">业务数据类型</typeparam>
        /// <param name="command">逻辑命令</param>
        /// <param name="decoder">响应字节 → 业务数据的解析函数</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>业务数据</returns>
        protected async Task<T> SendForResultAsync<T>(
            Command command,
            Func<byte[], T> decoder,
            CancellationToken ct = default)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));

            var options = RetryOptions ?? new RetryOptions();
            int maxAttempts = IsRetryableCommand(command) ? options.EffectiveMaxAttempts : 1;
            int delayMs = options.EffectiveDelayMs;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var response = await SendAsync(command, ct).ConfigureAwait(false);

                    try
                    {
                        return decoder(response);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception decodeEx)
                    {
                        // 读命令收到不完整/语义不符的响应属于可重试的瞬时错误；
                        // 写命令或最后一次尝试直接按原契约抛出 DeviceException。
                        if (attempt < maxAttempts)
                        {
                            CommunicationLogger.LogInfo(Name,
                                $"{command.Id} 响应解析失败（第 {attempt}/{maxAttempts} 次）：{decodeEx.Message}，{delayMs}ms 后重试");
                            if (delayMs > 0)
                                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        CommunicationLogger.LogError(Name, $"解析响应失败: {command.Id}", decodeEx);
                        throw new DeviceDecodeException($"解析响应失败: {decodeEx.Message}", decodeEx);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < maxAttempts && IsRetryableReadException(command, ex))
                {
                    CommunicationLogger.LogInfo(Name,
                        $"{command.Id} 第 {attempt}/{maxAttempts} 次失败（{ex.Message}），{delayMs}ms 后重试");
                    if (delayMs > 0)
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 判断命令是否允许应用层重试。默认 Read 可重试，Write / NonQuery 不重试；
        /// 可通过 <see cref="Command.Retryable"/> 显式覆盖（只应对幂等写命令开启）。
        /// </summary>
        protected static bool IsRetryableCommand(Command command)
        {
            return command != null && (command.Retryable ?? command.Kind == CommandKind.Read);
        }

        /// <summary>
        /// 判断命令的通信异常是否允许在应用层重试。
        /// 默认规则：
        /// · 仅可重试命令生效；
        /// · 重试响应超时、坏帧/协议栈错误与响应解析失败（<see cref="DeviceDecodeException"/>）；
        /// · 不重试连接异常（<see cref="RequestConnectionException"/>，由 RequestScheduler 负责重连）；
        /// · 不重试设备协议错误响应（<see cref="DeviceProtocolException"/>）。
        /// 设备类可重写以支持特殊可重试错误（如明确的"设备忙"）。
        /// </summary>
        protected virtual bool IsRetryableReadException(Command command, Exception ex)
        {
            if (!IsRetryableCommand(command)) return false;
            return IsTransientRequestError(ex);
        }

        /// <summary>连接已由调度器重连，这里只判断响应阶段的瞬时错误，避免两层重试相乘。</summary>
        protected static bool IsTransientRequestError(Exception ex)
        {
            return ex is DeviceDecodeException
                || ex is RequestTimeoutException
                || (ex is RequestException && ex is not RequestConnectionException);
        }

        /// <summary>
        /// 执行带应用层重试的幂等操作（供自定义原始帧/多步读操作使用）。
        /// 默认对 <see cref="DeviceException"/> 与 <see cref="RequestException"/> 重试；
        /// 写操作、非幂等操作不得使用本方法。
        /// </summary>
        /// <typeparam name="T">结果类型</typeparam>
        /// <param name="operation">操作名（日志用）</param>
        /// <param name="action">单次尝试的异步操作</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>操作结果</returns>
        protected async Task<T> ExecuteWithRetryAsync<T>(
            string operation,
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            var options = RetryOptions ?? new RetryOptions();
            int maxAttempts = options.EffectiveMaxAttempts;
            int delayMs = options.EffectiveDelayMs;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await action(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < maxAttempts && IsRetryableOperationException(ex))
                {
                    CommunicationLogger.LogInfo(Name,
                        $"{operation} 第 {attempt}/{maxAttempts} 次失败（{ex.Message}），{delayMs}ms 后重试");
                    if (delayMs > 0)
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// 判断自定义幂等操作的可重试异常；默认重试解析失败与响应阶段瞬时错误，
        /// 不重试设备协议错误响应与连接异常。
        /// </summary>
        protected virtual bool IsRetryableOperationException(Exception ex)
        {
            return ex is DeviceDecodeException
                || (ex is DeviceException && ex is not DeviceProtocolException)
                || ex is RequestTimeoutException
                || (ex is RequestException && ex is not RequestConnectionException);
        }

        /// <summary>
        /// 发送单向命令（不等待响应）
        /// </summary>
        /// <param name="command">逻辑命令</param>
        /// <param name="ct">取消令牌</param>
        protected virtual async Task SendNonQueryAsync(
            Command command,
            CancellationToken ct = default)
        {
            var request = Codec.Encode(command);

            CommunicationLogger.LogSend(Name, command.Id, command.Kind.ToString(),
                ToLogText(Codec, request), request);
            OnBeforeSend(command, request);

            try
            {
                await RequestChannel.SendOnlyAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CommunicationLogger.LogError(Name, $"单向发送命令 [{command.Id}] 失败", ex);
                OnSendFailed(command, ex);
                throw;
            }
        }

        /// <summary>
        /// 日志用的文本视图。
        ///
        /// 二进制协议（Modbus 等）不能被当成 ASCII 直接打印 —— 过去
        /// <c>Encoding.ASCII.GetString(request)</c> 会让日志里充满乱码与控制字符。
        /// 这里改为：文本协议用 <see cref="IProtocolCodec.DecodeText"/>，
        /// 含不可打印字符时退回"可打印视图"。
        /// </summary>
        private static string ToLogText(IProtocolCodec codec, byte[] data)
        {
            if (data == null || data.Length == 0) return string.Empty;

            string decoded;
            try
            {
                decoded = codec.DecodeText(data) ?? string.Empty;
            }
            catch
            {
                return ToPrintable(data);
            }

            if (decoded.Length == 0) return ToPrintable(data);

            foreach (var c in decoded)
            {
                if (c < 0x20 && c != '\r' && c != '\n' && c != '\t')
                    return ToPrintable(data);
            }

            return decoded;
        }

        private static string ToPrintable(byte[] data)
        {
            var sb = new StringBuilder(data.Length);
            foreach (var b in data)
            {
                sb.Append(b == 0x0D || b == 0x0A || b == 0x09
                    ? (char)b
                    : b >= 0x20 && b < 0x7F ? (char)b : '.');
            }
            return sb.ToString();
        }

        /// <summary>
        /// 配置构造函数默认信息（子类可重写）
        /// </summary>
        protected virtual void ConstructDefaultInfo()
        {
            // 基类默认实现为空，子类可重写以设置设备特定默认值
        }

        /// <inheritdoc/>
        public virtual void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_connectionSource != null)
                _connectionSource.ConnectionStateChanged -= OnConnectionStateChanged;
            Pipeline.Dispose();
        }

        /// <inheritdoc/>
        public virtual async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            if (_connectionSource != null)
                _connectionSource.ConnectionStateChanged -= OnConnectionStateChanged;
            await Pipeline.DisposeAsync().ConfigureAwait(false);
        }
    }
}
