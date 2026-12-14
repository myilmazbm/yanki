// The take-over question (docs/m5-plan.md T13): another tab holds the app and answered "in a call"
// to this tab's "use here". A lazy part of the data layer's gate (`Gate.tsx`), loaded only when that
// answer arrives: rare, and never at start, so it stays out of the first load with its texts.
import { brand } from '@yanki/tokens';
import { Button, Dialog, DialogClose, useT } from '../../ui/index.ts';
import { callQuestionMessages } from './messages.ts';

export interface CallQuestionProps {
  readonly open: boolean;
  /** "Cancel": the other tab keeps the app and its call. */
  readonly onStay: () => void;
  /** "Leave the call and open here": the other tab leaves the call and hands the app over. */
  readonly onTake: () => void;
}

export function CallQuestion({ open, onStay, onTake }: CallQuestionProps) {
  const t = useT(callQuestionMessages);
  const product = { product: brand.name };
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next) onStay();
      }}
      title={t('callElsewhereTitle')}
      description={t('callElsewhereBody', product)}
      footer={
        <>
          <DialogClose>
            <Button variant="ghost">{t('callElsewhereStay')}</Button>
          </DialogClose>
          <Button variant="danger" onClick={onTake}>
            {t('callElsewhereTake')}
          </Button>
        </>
      }
    >
      {null}
    </Dialog>
  );
}
