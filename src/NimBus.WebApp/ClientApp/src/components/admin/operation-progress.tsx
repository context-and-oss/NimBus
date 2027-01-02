import { Badge } from "components/ui/badge";

/** One named step of an operation that runs several, and how it went. */
export interface OperationStep {
  name?: string;
  succeeded?: boolean;
  detail?: string | null;
}

interface OperationProgressProps {
  processed: number;
  succeeded: number;
  failed: number;
  errors?: string[];
  /** The outcome of each step, when the operation reports them. */
  steps?: OperationStep[] | null;
  isComplete: boolean;
}

export default function OperationProgress({
  processed,
  succeeded,
  failed,
  errors = [],
  steps,
  isComplete,
}: OperationProgressProps) {
  const total = processed;
  const progressPercent = total > 0 ? Math.round((succeeded / total) * 100) : 0;
  const hasSteps = !!steps && steps.length > 0;

  return (
    <div className="space-y-3">
      <div className="flex items-center gap-3">
        <div className="flex-1 bg-muted rounded-full h-2.5">
          <div
            className="bg-green-600 dark:bg-green-500 h-2.5 rounded-full transition-all duration-300"
            style={{ width: `${progressPercent}%` }}
          />
        </div>
        <span className="text-sm text-muted-foreground whitespace-nowrap">
          {succeeded}/{total}
        </span>
      </div>

      <div className="flex gap-3 text-sm">
        <span className="flex items-center gap-1">
          <Badge variant="success" size="sm">
            {succeeded}
          </Badge>
          succeeded
        </span>
        {failed > 0 && (
          <span className="flex items-center gap-1">
            <Badge variant="error" size="sm">
              {failed}
            </Badge>
            failed
          </span>
        )}
        {!isComplete && (
          <span className="text-muted-foreground italic">Processing...</span>
        )}
      </div>

      {hasSteps && (
        <ul aria-label="Steps" className="space-y-2 text-sm">
          {steps.map((step, i) => (
            <li key={i} className="flex items-start gap-2">
              {/* A fixed width keeps the step names aligned under each other. */}
              <span className="w-16 shrink-0">
                <Badge variant={step.succeeded ? "success" : "error"} size="sm">
                  {step.succeeded ? "Done" : "Failed"}
                </Badge>
              </span>
              <div className="min-w-0">
                <p className="font-medium break-words">{step.name}</p>
                {step.detail && (
                  <p
                    className={
                      step.succeeded
                        ? "text-xs text-muted-foreground break-words"
                        : "text-xs text-red-600 dark:text-red-400 break-words"
                    }
                  >
                    {step.detail}
                  </p>
                )}
              </div>
            </li>
          ))}
        </ul>
      )}

      {/* A failed step shows its own error, so the list would only repeat it. */}
      {!hasSteps && errors.length > 0 && (
        <div className="mt-2 max-h-32 overflow-y-auto">
          <p className="text-xs font-medium text-red-700 dark:text-red-300 mb-1">Errors:</p>
          <ul className="text-xs text-red-600 dark:text-red-400 space-y-0.5">
            {errors.map((err, i) => (
              <li key={i} className="font-mono break-all">
                {err}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
