using System;
using DeviceLink.DataLink;
using DeviceLink.Pipeline.Layering;
using DeviceLink.Protocol;
using DeviceLink.Session;
using DeviceLink.Transport;
using DeviceLink.Requests;

namespace DeviceLink.Pipeline
{
    /// <summary>
    /// 把既有组件实例包装成 <see cref="IOsiComponent"/> 的唯一入口。
    ///
    /// 规则：
    /// · 已登记的组件（<see cref="OsiLayerRegistry"/>）以登记信息为准；
    /// · 未登记的组件按接口语义兜底：<c>IFrameStrategy</c> 是 L2 契约、
    ///   <c>IRequestChannel</c> 是实现协议会话语义（如 MQTT）的 L5 契约、
    ///   <c>IProtocolCodec</c> 是 L7 协议应用契约
    ///   （工业协议不单列 L6 表示层，编码/字节序属于协议语义）；
    /// · <see cref="RequestScheduler"/> 属于应用层基础设施，拒绝登记为协议组件。
    /// · <c>IPhysicalTransport</c> 层高不一致（串口只有 L1、TCP 覆盖 L1-L4），
    ///   <b>必须显式登记</b>，不做兜底 —— 猜错的代价比报错更大。
    /// </summary>
    internal static class OsiComponentFactory
    {
        /// <summary>按运行时类型分派包装。</summary>
        public static IOsiComponent Describe(object instance)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));

            return instance switch
            {
                RequestScheduler => throw new InvalidOperationException(
                    "RequestScheduler 是应用层请求调度服务，不是协议层，不参与 OSI 协议堆栈校验。"),
                IFrameStrategy strategy => DescribeFrameStrategy(strategy),
                IRequestChannel requestChannel => DescribeSession(requestChannel),
                IProtocolCodec protocol => DescribeProtocol(protocol),
                IPhysicalTransport transport => OsiComponentDescriptor.FromRegistry(transport),
                _ => throw new ArgumentException(
                    $"无法确定 {instance.GetType().Name} 的 OSI 层归属，请先在 OsiComponentRegistrations 中登记。",
                    nameof(instance))
            };
        }

        private static IOsiComponent DescribeFrameStrategy(IFrameStrategy strategy)
        {
            if (OsiLayerRegistry.TryGet(strategy.GetType(), out var decl) && decl != null)
                return OsiComponentDescriptor.FromRegistry(strategy);

            return OsiComponentDescriptor.Create(
                strategy, strategy.Name, OsiLayerSet.Of(OsiLayer.DataLink),
                reason: "自定义帧策略：IFrameStrategy 即 L2 契约，按 L2 登记。");
        }

        private static IOsiComponent DescribeSession(IRequestChannel requestChannel)
        {
            if (OsiLayerRegistry.TryGet(requestChannel.GetType(), out var decl) && decl != null)
                return OsiComponentDescriptor.FromRegistry(requestChannel);

            return OsiComponentDescriptor.Create(
                requestChannel, requestChannel.Name, OsiLayerSet.Of(OsiLayer.Session),
                reason: "自定义会话：IRequestChannel 即 L5 契约，按 L5 登记。");
        }

        private static IOsiComponent DescribeProtocol(IProtocolCodec protocol)
        {
            if (OsiLayerRegistry.TryGet(protocol.GetType(), out var decl) && decl != null)
                return OsiComponentDescriptor.FromRegistry(protocol);

            return OsiComponentDescriptor.Create(
                protocol, protocol.ProtocolName,
                OsiLayerSet.Of(OsiLayer.Application),
                reason: "自定义编解码器：IProtocolCodec 即 L7 协议应用契约，按 L7 登记。");
        }
    }
}
