using System;
using System.Collections.Generic;
using DeviceLink.DataLink;
using DeviceLink.Protocol;
using DeviceLink.Transport;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 协议注册表 —— 全框架唯一的协议定义入口。
    ///
    /// 登记内容：按协议推导 L2 帧策略（CreateFrameStrategy）。
    /// 新增协议在此登记后，构建管道时可免显式指定帧策略。
    /// </summary>
    public static class ProtocolRegistry
    {
        /// <summary>单个协议的内部注册信息：帧策略工厂。</summary>
        private sealed class ProtocolDefinition
        {
            public ProtocolDefinition(
                Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> createFrameStrategy)
            {
                CreateFrameStrategy = createFrameStrategy;
            }

            public Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> CreateFrameStrategy { get; }
        }

        private static readonly Dictionary<Type, ProtocolDefinition> _definitions = new();
        private static readonly object _sync = new();

        static ProtocolRegistry()
        {
            RegisterDefaults();
        }

        /// <summary>登记一个协议定义。重复登记会覆盖旧值。</summary>
        public static void Register(
            Type codecType,
            Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> createFrameStrategy)
        {
            if (codecType == null) throw new ArgumentNullException(nameof(codecType));
            if (createFrameStrategy == null) throw new ArgumentNullException(nameof(createFrameStrategy));

            lock (_sync)
            {
                _definitions[codecType] = new ProtocolDefinition(createFrameStrategy);
            }
        }

        /// <summary>该协议是否已登记。</summary>
        public static bool IsRegistered(IProtocolCodec codec)
        {
            if (codec == null) return false;
            lock (_sync)
            {
                return _definitions.ContainsKey(codec.GetType());
            }
        }

        /// <summary>取该协议在指定传输上的推荐帧策略；未登记返回 null。</summary>
        public static IFrameStrategy? TryCreateFrameStrategy(IProtocolCodec codec, IPhysicalTransport? transport)
        {
            var definition = Find(codec);
            return definition?.CreateFrameStrategy(codec, transport);
        }

        private static ProtocolDefinition? Find(IProtocolCodec codec)
        {
            if (codec == null) return null;

            lock (_sync)
            {
                if (_definitions.TryGetValue(codec.GetType(), out var exact))
                    return exact;

                foreach (var pair in _definitions)
                {
                    if (pair.Key.IsInstanceOfType(codec))
                        return pair.Value;
                }
            }

            return null;
        }

        // ───────────────────────── 默认登记 ─────────────────────────

        private static void RegisterDefaults()
        {
            Register(
                typeof(ModbusRtuCodec),
                (c, _) => new ModbusRtuFrameStrategy(((ModbusRtuCodec)c).SlaveAddress));

            Register(
                typeof(ZqwlCodec),
                (_, __) => new ZqwlFrameStrategy());

            Register(
                typeof(ScpiCodec),
                FromTerminator);

            Register(
                typeof(ConSTCodec),
                FromTerminator);
        }

        private static IFrameStrategy FromTerminator(IProtocolCodec codec, IPhysicalTransport? _)
        {
            if (codec is IFramedProtocol framed && framed.FrameTerminator.Length > 0)
                return new DelimiterFrameStrategy(framed.FrameTerminator);

            throw new InvalidOperationException(
                $"协议 {codec.ProtocolName} 未提供帧终止符，无法推导分隔符帧策略。");
        }
    }
}
