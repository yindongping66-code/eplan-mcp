using System;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// Worker 结构化错误。内部协议里映射为 JSON-RPC error，
    /// error.data = {code, message, retryable, outcomeUnknown, details}。
    /// 未实现 / API gap 一律用 code = "NOT_IMPLEMENTED"，不假装成功。
    /// </summary>
    public sealed class WorkerException : Exception
    {
        public string Code { get; private set; }
        public bool Retryable { get; private set; }
        public bool OutcomeUnknown { get; private set; }
        public JObject Details { get; private set; }

        public WorkerException(string code, string message, bool retryable = false,
            bool outcomeUnknown = false, JObject details = null)
            : base(message)
        {
            Code = code;
            Retryable = retryable;
            OutcomeUnknown = outcomeUnknown;
            Details = details ?? new JObject();
        }

        public JObject ToDataJson()
        {
            return new JObject
            {
                ["code"] = Code,
                ["message"] = Message,
                ["retryable"] = Retryable,
                ["outcomeUnknown"] = OutcomeUnknown,
                ["details"] = Details.DeepClone()
            };
        }

        public static WorkerException Validation(string message, JObject details = null)
        {
            return new WorkerException("VALIDATION_ERROR", message, details: details);
        }

        public static WorkerException PolicyDenied(string message, JObject details = null)
        {
            return new WorkerException("POLICY_DENIED", message, details: details);
        }

        public static WorkerException NotImplemented(string message, JObject details = null)
        {
            return new WorkerException("NOT_IMPLEMENTED", message, details: details);
        }

        public static WorkerException NotFound(string message, JObject details = null)
        {
            return new WorkerException("NOT_FOUND", message, details: details);
        }

        public static WorkerException EplanUnavailable(string message, JObject details = null)
        {
            return new WorkerException("EPLAN_UNAVAILABLE", message, retryable: true, details: details);
        }

        /// <summary>把任意异常包装成结构化错误；已是 WorkerException 则原样返回。</summary>
        public static WorkerException Wrap(Exception ex, string context, bool outcomeUnknown = false)
        {
            var we = ex as WorkerException;
            if (we != null) return we;
            var inner = ex;
            // 反射调用会包一层 TargetInvocationException，拆出真实原因。
            while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
                inner = inner.InnerException;
            var details = new JObject
            {
                ["context"] = context,
                ["exceptionType"] = inner.GetType().FullName
            };
            if (inner.InnerException != null)
                details["innerMessage"] = inner.InnerException.Message;
            return new WorkerException("EPLAN_ERROR",
                context + " 失败：" + inner.Message,
                retryable: false, outcomeUnknown: outcomeUnknown, details: details);
        }
    }
}
