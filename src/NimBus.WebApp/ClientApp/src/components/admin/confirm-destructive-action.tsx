import { useState } from "react";
import {
  Modal,
  ModalHeader,
  ModalBody,
  ModalFooter,
} from "components/ui/modal";
import { Button } from "components/ui/button";
import { Input } from "components/ui/input";

interface ConfirmDestructiveActionProps {
  isOpen: boolean;
  onClose: () => void;
  onConfirm: () => void;
  title: string;
  description: string;
  confirmText: string;
  isLoading?: boolean;
  /**
   * Label for the confirm button. Defaults to "Permanently <last word of the
   * title>", which reads well for titles ending in the noun being acted on
   * ("Delete All Events" -> "Permanently events"). Pass this when the title
   * doesn't end that way.
   */
  confirmLabel?: string;
  /** Require exact casing when the confirmed value is a case-sensitive resource id. */
  caseSensitive?: boolean;
  /**
   * "danger" (default) for deletes and purges: red button and an undo warning.
   * "primary" for recovery operations that replay messages:
   * still typed-confirmed, but neither red nor described as irreversible.
   */
  tone?: "danger" | "primary";
}

export default function ConfirmDestructiveAction({
  isOpen,
  onClose,
  onConfirm,
  title,
  description,
  confirmText,
  isLoading = false,
  confirmLabel,
  caseSensitive = false,
  tone = "danger",
}: ConfirmDestructiveActionProps) {
  const [inputValue, setInputValue] = useState("");
  const isMatch = caseSensitive
    ? inputValue === confirmText
    : inputValue.toLowerCase() === confirmText.toLowerCase();

  const handleClose = () => {
    setInputValue("");
    onClose();
  };

  const handleConfirm = () => {
    if (isMatch) {
      onConfirm();
      setInputValue("");
    }
  };

  return (
    <Modal isOpen={isOpen} onClose={handleClose} size="md" label={title}>
      <ModalHeader onClose={handleClose}>{title}</ModalHeader>
      <ModalBody>
        <div className="space-y-4">
          <p className="text-sm text-muted-foreground">{description}</p>
          {tone === "danger" && (
            <div className="bg-status-danger-50 border border-status-danger/30 dark:bg-red-950/30 dark:border-red-900/60 rounded-nb-md p-3 flex items-start gap-2">
              <span
                aria-hidden="true"
                className="text-status-danger font-bold leading-tight"
              >
                ⚠
              </span>
              <p className="text-sm text-status-danger-ink dark:text-red-200 font-semibold m-0">
                This action cannot be undone.
              </p>
            </div>
          )}
          <div>
            <label className="block text-sm font-medium text-foreground mb-1">
              Type <span className="font-mono font-bold">{confirmText}</span> to
              confirm
            </label>
            <Input
              value={inputValue}
              onChange={(e) => setInputValue(e.target.value)}
              placeholder={confirmText}
              disabled={isLoading}
            />
          </div>
        </div>
      </ModalBody>
      <ModalFooter>
        <Button
          variant="ghost"
          colorScheme="gray"
          onClick={handleClose}
          disabled={isLoading}
        >
          Cancel
        </Button>
        <Button
          variant="solid"
          colorScheme={tone === "danger" ? "red" : "primary"}
          onClick={handleConfirm}
          disabled={!isMatch || isLoading}
          isLoading={isLoading}
        >
          {confirmLabel ??
            `Permanently ${title.toLowerCase().replace(/^.*\s/, "")}`}
        </Button>
      </ModalFooter>
    </Modal>
  );
}
