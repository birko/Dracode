namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Categorizes failures that are only text (a step the model marks failed with tool output, an exception, a timeout)
    /// as transient or permanent. A failed model call is not judged here: it comes classified by its provider
    /// (Birko's <c>LlmFailure</c>, TASK-129), so HTTP codes, rate limits and quotas are no longer read out of words, where
    /// "line 500" read as a server error and an exhausted quota as worth retrying.
    /// </summary>
    public static class ErrorClassifier
    {
        /// <summary>
        /// Error category determining retry behavior
        /// </summary>
        public enum ErrorCategory
        {
            /// <summary>
            /// Unknown error type - treat as permanent by default
            /// </summary>
            Unknown,
            
            /// <summary>
            /// Transient errors that can be retried (network, timeout, rate limit)
            /// </summary>
            Transient,
            
            /// <summary>
            /// Permanent errors that should not be retried (syntax, configuration)
            /// </summary>
            Permanent
        }

        private static readonly string[] TransientErrorPatterns = new[]
        {
            // Network errors
            "network error",
            "connection timeout",
            "connection reset",
            "unable to connect",
            "could not connect",
            "timed out",
            "timeout",
            "no connection",
            "connection refused",
            "connection failed",
            "socket error",
            "host unreachable",
            "network unreachable",
            
            
            "overloaded",
            "capacity exceeded",
            "try again later",
            "temporarily unavailable",
            "throttled"
        };

        private static readonly string[] PermanentErrorPatterns = new[]
        {
            // Authentication & Authorization
            "unauthorized",
            "authentication failed",
            "invalid api key",
            "invalid token",
            "forbidden",
            "access denied",
            "permission denied",
            
            // Configuration errors
            "invalid configuration",
            "invalid model",
            "model not found",
            "invalid parameter",
            "invalid request",
            
            // Syntax & Validation errors
            "syntax error",
            "parse error",
            "validation error",
            "invalid json",
            "invalid format",
            "schema violation",
            
            // Resource not found
            "404",
            "not found",
            "does not exist",
            "resource not found",
            
            // Content policy violations
            "content policy",
            "content filter",
            "safety violation",
            "blocked by policy"
        };

        /// <summary>
        /// The category a plan step stores (Birko's typed one, TASK-126). <see cref="ErrorCategory.Unknown"/> has no
        /// counterpart there: it is stored as null — not classified.
        /// </summary>
        public static Birko.AI.Models.ErrorCategory? ToStepCategory(ErrorCategory category) => category switch
        {
            ErrorCategory.Transient => Birko.AI.Models.ErrorCategory.Transient,
            ErrorCategory.Permanent => Birko.AI.Models.ErrorCategory.Permanent,
            _ => null
        };

        /// <summary>
        /// Classifies an error message into a category
        /// </summary>
        /// <param name="errorMessage">Error message to classify</param>
        /// <returns>Error category</returns>
        /// <summary>How a task the acceptance check failed for good is described (TASK-025); always permanent.</summary>
        public const string AcceptanceFailurePrefix = "acceptance check failed";

        /// <summary>How a task that used its automatic attempts is described (TASK-288); always permanent, and no fix task.</summary>
        public const string AttemptsSpentPrefix = "automatic attempts used up";

        /// <summary>How a task whose every agent type escalated is described (TASK-258); permanent, and it files its own fix task.</summary>
        public const string UnassignablePrefix = "No agent type could take";

        public static ErrorCategory Classify(string? errorMessage)
        {
            if (string.IsNullOrWhiteSpace(errorMessage))
            {
                return ErrorCategory.Unknown;
            }

            var lowerError = errorMessage.ToLowerInvariant();

            // The acceptance check's own failure (TASK-025): its text quotes criteria and notes, which may name any
            // transient word, and rerunning the same work cannot meet them
            if (lowerError.StartsWith(AcceptanceFailurePrefix, StringComparison.Ordinal)
                || lowerError.StartsWith(AttemptsSpentPrefix, StringComparison.Ordinal))
            {
                return ErrorCategory.Permanent;
            }

            // Check transient patterns first (more common, prioritize retries)
            foreach (var pattern in TransientErrorPatterns)
            {
                if (lowerError.Contains(pattern))
                {
                    return ErrorCategory.Transient;
                }
            }

            // Check permanent patterns
            foreach (var pattern in PermanentErrorPatterns)
            {
                if (lowerError.Contains(pattern))
                {
                    return ErrorCategory.Permanent;
                }
            }

            // Default to transient for unknown errors - retry logic has its own max retry limit,
            // so it's safer to attempt a retry than to permanently fail on an unrecognized error
            return ErrorCategory.Transient;
        }

        /// <summary>
        /// Checks if an error is retriable
        /// </summary>
        /// <param name="errorMessage">Error message to check</param>
        /// <returns>True if error should be retried</returns>
        public static bool IsTransient(string? errorMessage)
        {
            return Classify(errorMessage) == ErrorCategory.Transient;
        }

        /// <summary>
        /// Checks if an error is permanent and should not be retried
        /// </summary>
        /// <param name="errorMessage">Error message to check</param>
        /// <returns>True if error should not be retried</returns>
        public static bool IsPermanent(string? errorMessage)
        {
            return Classify(errorMessage) == ErrorCategory.Permanent;
        }
    }
}
