using System;
using System.Collections.Generic;

namespace DevBridge.Core
{
    /// <summary>
    /// Executes ordered sequence steps and guarantees cleanup actions run even if a step fails.
    /// </summary>
    public static class SequenceExecutor
    {
        public static List<Dictionary<string, object>> RunWithCleanup<TStep>(
            IList<TStep> steps,
            Action<TStep, int> executeStep,
            IList<string> cleanupCommands,
            Action<string> executeCleanup,
            bool stopOnError,
            out List<string> cleanupErrors,
            out bool hadStepError)
        {
            List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
            cleanupErrors = new List<string>();
            hadStepError = false;

            try
            {
                if (steps != null)
                {
                    for (int i = 0; i < steps.Count; i++)
                    {
                        try
                        {
                            executeStep(steps[i], i);
                            results.Add(new Dictionary<string, object>
                            {
                                ["index"] = i,
                                ["ok"] = true
                            });
                        }
                        catch (Exception ex)
                        {
                            hadStepError = true;
                            results.Add(new Dictionary<string, object>
                            {
                                ["index"] = i,
                                ["ok"] = false,
                                ["error"] = ex.Message
                            });
                            if (stopOnError) break;
                        }
                    }
                }
            }
            finally
            {
                if (cleanupCommands != null && executeCleanup != null)
                {
                    for (int i = 0; i < cleanupCommands.Count; i++)
                    {
                        string cmd = cleanupCommands[i];
                        if (string.IsNullOrWhiteSpace(cmd)) continue;
                        try
                        {
                            executeCleanup(cmd);
                        }
                        catch (Exception ex)
                        {
                            cleanupErrors.Add($"{cmd}: {ex.Message}");
                        }
                    }
                }
            }

            return results;
        }
    }
}
