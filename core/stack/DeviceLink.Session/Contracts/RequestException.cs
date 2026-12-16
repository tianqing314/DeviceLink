using System;

namespace DeviceLink.Requests
{
    /// <summary>请求/响应通道异常基类。</summary>
    public class RequestException : Exception
    {
        /// <summary>初始化请求异常。</summary>
        public RequestException() : base() { }

        /// <summary>初始化请求异常。</summary>
        public RequestException(string message) : base(message) { }

        /// <summary>初始化请求异常。</summary>
        public RequestException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>请求超时异常。</summary>
    public class RequestTimeoutException : RequestException
    {
        /// <summary>初始化请求超时异常。</summary>
        public RequestTimeoutException() : base() { }

        /// <summary>初始化请求超时异常。</summary>
        public RequestTimeoutException(string message) : base(message) { }

        /// <summary>初始化请求超时异常。</summary>
        public RequestTimeoutException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>请求连接异常。</summary>
    public class RequestConnectionException : RequestException
    {
        /// <summary>初始化请求连接异常。</summary>
        public RequestConnectionException() : base() { }

        /// <summary>初始化请求连接异常。</summary>
        public RequestConnectionException(string message) : base(message) { }

        /// <summary>初始化请求连接异常。</summary>
        public RequestConnectionException(string message, Exception innerException) : base(message, innerException) { }
    }
}
