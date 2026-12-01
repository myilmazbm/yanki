import { isStandardEmoji, STANDARD_EMOJI } from '@yanki/core';
import { useEffect, useId, useRef, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { cx, useT } from '../../ui/index.ts';
import { reactionPickerMessages } from './picker/messages.ts';

/** Columns of the grid (the arrow keys move by one, up and down by a row). */
const COLUMNS = 8;
/** The quick row: common reactions, first. Every one is in the standard set (checked below). */
const QUICK = ['👍', '❤️', '😂', '🎉', '😮', '😢', '🙏', '👀'];
/** Skin tone modifiers (U+1F3FB–U+1F3FF): the grid shows each emoji once, without a tone. */
function toned(emoji: string): boolean {
  for (const char of emoji) {
    const code = char.codePointAt(0) ?? 0;
    if (code >= 0x1f3fb && code <= 0x1f3ff) return true;
  }
  return false;
}

let base: readonly string[] | undefined;

/** The standard set (Unicode Emoji 15.1, P11) in its file's order, the toned variants left out. */
function baseSet(): readonly string[] {
  base ??= STANDARD_EMOJI.filter((emoji) => !toned(emoji));
  return base;
}

/**
 * The reaction picker (loads when first opened): a quick row of common reactions, then the whole
 * standard set (K8) in its order, each emoji once (the skin tone variants of the set are left
 * out of the grid; the server takes any of them). One focusable grid: the arrow keys move (up and
 * down by a row), Home and End go to the ends, Enter or Space picks; each option's name is its
 * emoji, which screen readers read by name.
 */
export default function EmojiPicker({ onPick }: { readonly onPick: (emoji: string) => void }) {
  const t = useT(reactionPickerMessages);
  const listId = useId();
  const quick = QUICK.filter((emoji) => isStandardEmoji(emoji));
  const all = [...quick, ...baseSet().filter((emoji) => !quick.includes(emoji))];
  const [active, setActive] = useState(0);
  const list = useRef<HTMLDivElement>(null);
  const optionId = (index: number): string => `${listId}-${String(index)}`;

  useEffect(() => {
    list.current?.focus();
  }, []);
  useEffect(() => {
    document.getElementById(optionId(active))?.scrollIntoView({ block: 'nearest' });
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the id prefix never changes
  }, [active]);

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    let next = active;
    switch (event.key) {
      case 'ArrowRight':
        next = active + 1;
        break;
      case 'ArrowLeft':
        next = active - 1;
        break;
      case 'ArrowDown':
        next = active + COLUMNS;
        break;
      case 'ArrowUp':
        next = active - COLUMNS;
        break;
      case 'Home':
        next = 0;
        break;
      case 'End':
        next = all.length - 1;
        break;
      case 'Enter':
      case ' ': {
        event.preventDefault();
        const emoji = all[active];
        if (emoji !== undefined) onPick(emoji);
        return;
      }
      default:
        return;
    }
    event.preventDefault();
    setActive(Math.min(Math.max(next, 0), all.length - 1));
  };

  return (
    <div className="flex w-(--yk-layout-dialog-sm) max-w-full flex-col gap-1">
      <p className="text-xs text-fg-muted">{t('pickerHint')}</p>
      <div
        ref={list}
        role="listbox"
        tabIndex={0}
        aria-label={t('pickerLabel')}
        aria-activedescendant={optionId(active)}
        onKeyDown={onKeyDown}
        className="grid max-h-64 grid-cols-8 gap-0.5 overflow-y-auto rounded-sm outline-none focus-visible:outline-solid"
      >
        {all.map((emoji, index) => (
          // The grid holds the focus and drives the options (`aria-activedescendant`); a press
          // picks.
          // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/interactive-supports-focus
          <div
            key={emoji}
            id={optionId(index)}
            role="option"
            aria-selected={index === active}
            className={cx(
              'flex aspect-square cursor-default items-center justify-center rounded-sm text-xl hover:bg-hover',
              index === active ? 'bg-selected' : '',
            )}
            onMouseDown={(event) => {
              event.preventDefault();
            }}
            onClick={() => {
              onPick(emoji);
            }}
          >
            {emoji}
          </div>
        ))}
      </div>
    </div>
  );
}
