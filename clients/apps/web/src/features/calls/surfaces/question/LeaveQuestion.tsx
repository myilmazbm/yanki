// "You are in a call. Leave it and …?" (docs/m5-plan.md K8): asked before a button of a
// conversation takes the person out of the call this device is in, as the meeting link and the
// create form ask it (`meeting/link/link.tsx`). A lazy chunk: loaded by the press that needs it
// (`actions.ts`), drawn by the band's slot.
import { useEffect, useRef } from 'react';
import { Button, Dialog, useT } from '../../../../ui/index.ts';
import type { AskedAction } from '../actions.ts';
import { questionMessages } from './messages.ts';

export interface LeaveQuestionProps {
  /** What the person pressed. */
  readonly action: AskedAction;
  readonly onLeave: () => void;
  readonly onStay: () => void;
}

function wordsOf(action: AskedAction) {
  switch (action.kind) {
    case 'ring':
      return ['startCall', 'leaveStart'] as const;
    case 'meeting':
      return ['startMeeting', 'leaveStart'] as const;
    case 'join':
      return [action.call.kind === 'meeting' ? 'joinMeeting' : 'joinCall', 'leaveJoin'] as const;
    case 'answer':
      return ['answerCall', 'leaveAnswer'] as const;
  }
}

export function LeaveQuestion({ action, onLeave, onStay }: LeaveQuestionProps) {
  const t = useT(questionMessages);
  const [question, leave] = wordsOf(action);
  // The person went elsewhere with the question open (the browser's back): it is "stay", so it does
  // not wait for them when they come back. A moment later: React's development mode runs an effect
  // twice. An answered question is not dropped: a refusal's sentence may stand in its place by then.
  const stay = useRef(onStay);
  const drawn = useRef(false);
  const answered = useRef(false);
  useEffect(() => {
    drawn.current = true;
    const drop = stay.current;
    return () => {
      drawn.current = false;
      setTimeout(() => {
        if (!drawn.current && !answered.current) drop();
      }, 0);
    };
  }, []);
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open) onStay();
      }}
      title={t('title')}
      description={t(question)}
      footer={
        <>
          <Button variant="secondary" onClick={onStay}>
            {t('stay')}
          </Button>
          <Button
            variant="primary"
            onClick={() => {
              answered.current = true;
              onLeave();
            }}
          >
            {t(leave)}
          </Button>
        </>
      }
    >
      {null}
    </Dialog>
  );
}
