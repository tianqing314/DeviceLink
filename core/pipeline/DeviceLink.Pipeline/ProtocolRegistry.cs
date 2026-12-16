using System;
using System.Collections.Generic;
using DeviceLink.DataLink;
using DeviceLink.Pipeline.Layering;
using DeviceLink.Requests;
using DeviceLink.Protocol;
using DeviceLink.Session;
using DeviceLink.Transport;

namespace DeviceLink.Pipeline
{
    /// <summary>单个协议的完整注册信息：帧策略工厂、协议画像与编解码器层归属。</summary>
    public sealed class ProtocolDefinition
    {
        internal ProtocolDefinition(
            Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> createFrameStrategy,
            Func<IPhysicalTransport?, OsiStackProfile> resolveProfile)
        {
            CreateFrameStrategy = createFrameStrategy;
            ResolveProfile = resolveProfile;
        }

        /// <summary>按协议实例与传输介质创建帧策略。</summary>
        public Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> CreateFrameStrategy { get; }

        /// <summary>按传输介质选择协议画像。</summary>
        public Func<IPhysicalTransport?, OsiStackProfile> ResolveProfile { get; }
    }

    /// <summary>
    /// 协议注册表 —— 全框架唯一的协议定义入口。
    ///
    /// 一次登记同时提供：
    /// · 帧策略推导（ProtocolDefinition.CreateFrameStrategy）；
    /// · 协议画像选择（ProtocolDefinition.ResolveProfile）；
    /// · 编解码器在 OSI 模型中的层归属（统一登记为 L7）。
    ///
    /// 这样新增协议无需再分别修改帧策略绑定、画像表与组件登记表。
    /// </summary>
    public static class ProtocolRegistry
    {
        private static readonly Dictionary<Type, ProtocolDefinition> _definitions = new();
        private static readonly object _sync = new();

        static ProtocolRegistry()
        {
            RegisterDefaults();
        }

        /// <summary>登记一个协议定义。重复登记会覆盖旧值。</summary>
        public static void Register(
            Type codecType,
            Func<IProtocolCodec, IPhysicalTransport?, IFrameStrategy> createFrameStrategy,
            Func<IPhysicalTransport?, OsiStackProfile> resolveProfile)
        {
            if (codecType == null) throw new ArgumentNullException(nameof(codecType));
            if (createFrameStrategy == null) throw new ArgumentNullException(nameof(createFrameStrategy));
            if (resolveProfile == null) throw new ArgumentNullException(nameof(resolveProfile));

            lock (_sync)
            {
                _definitions[codecType] = new ProtocolDefinition(createFrameStrategy, resolveProfile);
            }

            // 编解码器统一归入应用层协议（L7），与协议定义一起登记，避免两张表漂移
            OsiLayerRegistry.Register(
                codecType,
                codecType.Name,
                OsiLayerSet.Of(OsiLayer.Application),
                reason: "协议编解码器：L7 应用层协议（字节序/编码属于协议应用语义）。");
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

        /// <summary>取该协议在指定传输上的协议画像；未登记返回 null。</summary>
        public static OsiStackProfile? TryResolveProfile(
            IProtocolCodec codec, IPhysicalTransport? transport, IRequestChannel? requestChannel = null)
        {
            if (requestChannel is MqttSession) return OsiProfiles.Mqtt;

            var definition = Find(codec);
            return definition?.ResolveProfile(transport);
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

        // ───────────────────────── 传输介质判别 ─────────────────────────

        /// <summary>是否 IP 网络传输（TCP/UDP）。</summary>
        public static bool IsIpTransport(IPhysicalTransport? transport)
            => transport is TcpTransport || transport is UdpTransport;

        /// <summary>是否蓝牙 SPP 传输。</summary>
        public static bool IsBluetoothTransport(IPhysicalTransport? transport)
            => transport is BluetoothTransport;

        /// <summary>是否 Zigbee 透传模块传输。</summary>
        public static bool IsZigbeeTransport(IPhysicalTransport? transport)
            => transport is ZigbeeTransport;

        // ───────────────────────── 默认登记 ─────────────────────────

        private static void RegisterDefaults()
        {
            Register(
                typeof(ModbusTcpCodec),
                (_, __) => new LengthPrefixedFrameStrategy(
                    lengthFieldOffset: ModbusTcpCodec.LengthFieldOffset),
                _ => OsiProfiles.ModbusTcp);

            Register(
                typeof(ModbusRtuCodec),
                (c, _) => new ModbusRtuFrameStrategy(((ModbusRtuCodec)c).SlaveAddress),
                t => IsIpTransport(t) ? OsiProfiles.ModbusRtuOverTcp : OsiProfiles.ModbusRtu);

            Register(
                typeof(ZqwlCodec),
                (_, __) => new ZqwlFrameStrategy(),
                _ => OsiProfiles.Rs232);

            Register(
                typeof(ScpiCodec),
                (c, _) => FromTerminator(c),
                t => SelectTextProfile(t, OsiProfiles.ScpiOverTcp, OsiProfiles.ScpiOverRs232));

            Register(
                typeof(ConSTCodec),
                (c, _) => FromTerminator(c),
                t => SelectTextProfile(t, OsiProfiles.ConSTOverTcp, OsiProfiles.ConSTOverRs232));
        }

        private static IFrameStrategy FromTerminator(IProtocolCodec codec)
        {
            if (codec is IFramedProtocol framed && framed.FrameTerminator.Length > 0)
                return new DelimiterFrameStrategy(framed.FrameTerminator);

            throw new InvalidOperationException(
                $"协议 {codec.ProtocolName} 未提供帧终止符，无法推导分隔符帧策略。");
        }

        private static OsiStackProfile SelectTextProfile(
            IPhysicalTransport? transport,
            OsiStackProfile ipProfile,
            OsiStackProfile serialProfile)
        {
            if (IsBluetoothTransport(transport)) return OsiProfiles.BluetoothSpp;
            if (IsZigbeeTransport(transport)) return OsiProfiles.ZigbeeTransparent;
            if (IsIpTransport(transport)) return ipProfile;
            return serialProfile;
        }
    }
}
