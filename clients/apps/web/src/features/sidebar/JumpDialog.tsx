import type { ChatState, ConversationView } from '@yanki/core';
import { useChatSelector, useDirectoryUser } from '@yanki/hooks';
import { foldForMatch } from '@yanki/i18n';
import { useEffect, useId, useRef, useState } from 'react';
import {
  ConversationTitleText,
  NamePlaceholder,
  useConversationTitler,
  useDirectoryCache,
  useUserName,
} from '../../data/index.ts';
import type { ConversationTitle } from '../../data/index.ts';
import { cx, Dialog, TextField, useListNavigation, useLocale, useT } from '../../ui/index.ts';
import { jumpMessages } from './jump/messages.ts';

/** At most this many matches are drawn; typing more narrows them. */
const MAX_RESULTS = 50;

const allConversations = (state: ChatState): readonly ConversationView[] => state.conversations;

/**
 * "Go to a chat" (Ctrl+G, or Ctrl+K outside text fields; the hint at its foot says so): a name
 * field over the conversations this device knows, matched by the folded name (`isik` finds `Işık`); a channel by its name and its team's (P20 (fz): "Genel ·
 * Operasyon", so `operasyon` finds that team's channels). Matches keep the list's order (newest activity first), those
 * where a word starts with the text first. Arrow keys move, Enter opens, Escape closes. Names of
 * direct conversations come from the directory cache; the ones it does not hold are asked for
 * once when the dialog opens. A name not known yet is the quiet placeholder of the list (P20 (cn))
 * and matches only the empty text, like a person the directory does not know.
 */
export function JumpDialog({
  open,
  onOpenChange,
  openConversation,
}: {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  /**
   * Opens a conversation: given by the shortcut gate, so this lazy part imports nothing of the
   * router (built while a lazy import of a first-load module split the first load; since
   * m5-web-diet it no longer does and the bridge is harmless, README "İlk yük").
   */
  readonly openConversation: (conversationId: string) => void;
}) {
  const t = useT(jumpMessages);
  const locale = useLocale();
  const directory = useDirectoryCache();
  const conversationTitle = useConversationTitler();
  const conversations = useChatSelector(allConversations);
  const [query, setQuery] = useState('');
  const [activeIndex, setActiveIndex] = useState(0);
  const [, setDirectoryVersion] = useState(0);
  const listId = useId();
  const list = useRef<HTMLUListElement>(null);

  useEffect(() => {
    if (!open) return undefined;
    directory.request(
      conversations.flatMap((view) =>
        view.type === 'dm' && view.dmPeerId !== undefined ? [view.dmPeerId] : [],
      ),
    );
    return directory.onChange(() => {
      setDirectoryVersion((version) => version + 1);
    });
  }, [open, directory, conversations]);

  const needle = foldForMatch(query.trim(), locale);
  const starts: Match[] = [];
  const contains: Match[] = [];
  for (const view of conversations) {
    if (starts.length >= MAX_RESULTS) break;
    const peerId = view.type === 'dm' ? view.dmPeerId : undefined;
    const peer = peerId === undefined ? undefined : directory.get(peerId);
    // The other person's name not answered yet (`undefined`) or not known (`null`), or the
    // conversation's kind not known yet (no `/sync` row): no name to match, as in the list.
    if (view.type === undefined || (view.type === 'dm' && typeof peer?.displayName !== 'string')) {
      if (needle === '') starts.push({ id: view.id, title: UNNAMED, unnamed: true, peerId });
      continue;
    }
    const title = conversationTitle(view, peer?.displayName ?? '');
    if (needle === '') {
      starts.push({ id: view.id, title });
      continue;
    }
    const folded = foldForMatch(title.full, locale);
    if (folded.startsWith(needle) || folded.includes(` ${needle}`))
      starts.push({ id: view.id, title });
    else if (folded.includes(needle)) contains.push({ id: view.id, title });
  }
  const matches = [...starts, ...contains].slice(0, MAX_RESULTS);
  const active = Math.min(activeIndex, Math.max(0, matches.length - 1));

  /**
   * Every way out empties the field, so the dialog always opens empty (the dialog stays mounted;
   * Radix reports only its own closes, a jump closes it from here). Never while it is open.
   */
  function close() {
    setQuery('');
    setActiveIndex(0);
    onOpenChange(false);
  }

  function go(id: string) {
    close();
    openConversation(id);
  }

  const navigation = useListNavigation({
    count: matches.length,
    activeIndex: active,
    onActiveIndexChange: setActiveIndex,
    focus: 'none',
  });

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (next) onOpenChange(true);
        else close();
      }}
      title={t('jumpTitle')}
      description={t('jumpDescription')}
    >
      <div className="flex flex-col gap-2">
        <TextField
          label={t('jumpField')}
          hideLabel
          value={query}
          role="combobox"
          aria-expanded
          aria-controls={listId}
          aria-autocomplete="list"
          {...(matches.length === 0 ? {} : { 'aria-activedescendant': navigation.itemId(active) })}
          autoComplete="off"
          onChange={(event) => {
            setQuery(event.currentTarget.value);
            setActiveIndex(0);
            if (list.current !== null) list.current.scrollTop = 0;
          }}
          onKeyDown={(event) => {
            navigation.onKeyDown(event);
            if (event.key === 'Enter' && !event.defaultPrevented) {
              const match = matches.at(active);
              if (match !== undefined) {
                event.preventDefault();
                go(match.id);
              }
            }
          }}
        />
        {matches.length === 0 ? (
          <p className="text-sm text-fg-muted" role="status">
            {t('jumpNoMatch')}
          </p>
        ) : null}
        <ul
          ref={list}
          id={listId}
          role="listbox"
          aria-label={t('jumpResults')}
          className="flex max-h-80 flex-col overflow-y-auto"
        >
          {matches.map((match, index) => (
            // Keys belong to the combobox's field (aria-activedescendant); the pointer toggles here.
            // eslint-disable-next-line jsx-a11y/click-events-have-key-events
            <li
              key={match.id}
              id={navigation.itemId(index)}
              role="option"
              aria-selected={index === active}
              className={cx(
                'cursor-pointer truncate rounded-sm border px-2 py-1.5 text-md',
                index === active
                  ? 'border-line-strong bg-hover'
                  : 'border-transparent hover:bg-hover',
              )}
              onPointerDown={(event) => {
                // Keep the focus in the field.
                event.preventDefault();
              }}
              onClick={() => {
                go(match.id);
              }}
            >
              {match.unnamed !== true ? (
                <ConversationTitleText title={match.title} />
              ) : match.peerId === undefined ? (
                <NamePlaceholder />
              ) : (
                <PeerName userId={match.peerId} />
              )}
            </li>
          ))}
        </ul>
        <p className="text-sm text-fg-muted">{t('jumpShortcut')}</p>
      </div>
    </Dialog>
  );
}

const UNNAMED: ConversationTitle = { name: '', team: undefined, full: '' };

interface Match {
  readonly id: string;
  readonly title: ConversationTitle;
  /** No name to show yet: the other person's (`peerId`) has not arrived, or the kind is unknown. */
  readonly unnamed?: boolean;
  readonly peerId?: string | undefined;
}

/** A direct conversation's other person without a name yet: the placeholder, or "Unknown user". */
function PeerName({ userId }: { readonly userId: string }) {
  const user = useDirectoryUser(userId);
  const name = useUserName(userId);
  return user === undefined ? <NamePlaceholder /> : <>{name}</>;
}
