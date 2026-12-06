import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import type {
  ChatState,
  ConversationView,
  DirectoryUser,
  SearchHighlight,
  SearchResult,
} from '@yanki/core';
import { useChatSelector, useOptionalChatClient } from '@yanki/hooks';
import { sortByText } from '@yanki/i18n';
import { CornerDownRight, Search } from 'lucide-react';
import { Fragment, useEffect, useId, useRef, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import {
  useChatClient,
  useConversation,
  useConversationName,
  useConversationNamer,
  useConversationTitler,
  useDirectoryCache,
  useM3Gate,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import { UserPicker } from '../../data/people/UserPicker.tsx';
import { MAIN_ID } from '../../shell/SectionLayout.tsx';
import { textMessages } from '../../text/messages.ts';
import { shownName } from '../../files/size.ts';
import {
  Banner,
  Button,
  Spinner,
  TextField,
  useFormatters,
  useLocale,
  useT,
} from '../../ui/index.ts';
import { onSearchFocusRequest, SEARCH_SHORTCUTS, takeSearchFocus } from './focus.ts';
import { searchMessages } from './messages.ts';
import { snippetPieces } from './snippet.ts';
import type { SearchTranslate } from './messages.ts';
import { MAX_FROM, MAX_QUERY_UNITS, MAX_TERMS } from './query.ts';
import type { SearchControls } from './query.ts';
import type { SearchParams } from './routes.ts';
import { hasStatus, useMessageSearch } from './useMessageSearch.ts';
import type { MessageSearch, SearchStatus } from './useMessageSearch.ts';

/**
 * `/search` (K9): one field for terms, phrases and the typed filters (`from:`, `in:`, `before:`,
 * `after:`, `has:file`), the same filters as controls, results newest first with their snippet (and
 * a file message's files, M4), conversation and sender. A result opens its message in its conversation (`/chat/<id>?seq=<seq>`, the one jump
 * entry point). The address keeps the query, so Back returns to the same results.
 */
export function SearchPage() {
  const t = useT(searchMessages);
  const client = useOptionalChatClient();
  return (
    <main id={MAIN_ID} tabIndex={-1} className="min-w-0 flex-1 overflow-y-auto bg-canvas">
      <div className="mx-auto flex max-w-4xl flex-col gap-4 p-6">
        <h1 className="text-xl font-semibold">{t('title')}</h1>
        {client === null ? <Spinner size="sm" label={t('loading')} /> : <ReadySearch />}
      </div>
    </main>
  );
}

const conversationsOf = (state: ChatState): readonly ConversationView[] => state.conversations;

function ReadySearch() {
  const t = useT(searchMessages);
  const params = useSearch({ from: '/_app/search' });
  const navigate = useNavigate();
  const client = useChatClient();
  const directory = useDirectoryCache();
  const gate = useM3Gate();
  const available = gate === 'open';
  const titler = useConversationTitler();
  const unknownPeer = useUserName(undefined);
  const [text, setText] = useState(params.q ?? '');
  const [conversation, setConversation] = useState(params.in);
  const [from, setFrom] = useState<readonly string[]>(
    params.from === undefined ? [] : params.from.split(','),
  );
  const [after, setAfter] = useState(params.after ?? '');
  const [until, setUntil] = useState(params.until ?? '');
  const [hasFile, setHasFile] = useState(params.has === 'file');
  const controls: SearchControls = {
    in: conversation,
    from,
    after: after === '' ? undefined : after,
    until: until === '' ? undefined : until,
    hasFile,
  };
  const search = useMessageSearch(text, controls, available, {
    client,
    directory,
    name: titler,
    unknownPeer,
  });

  // The address follows what is searched (replacing the entry: Back leaves the search screen).
  const wanted: SearchParams = {
    ...(text.trim() === '' ? {} : { q: text }),
    ...(conversation === undefined ? {} : { in: conversation }),
    ...(from.length === 0 ? {} : { from: from.join(',') }),
    ...(after === '' ? {} : { after }),
    ...(until === '' ? {} : { until }),
    ...(hasFile ? { has: 'file' as const } : {}),
  };
  const wantedKey = JSON.stringify(wanted);
  useEffect(() => {
    const timer = setTimeout(() => {
      void navigate({
        to: '/search',
        search: JSON.parse(wantedKey) as SearchParams,
        replace: true,
      });
    }, 500);
    return () => {
      clearTimeout(timer);
    };
  }, [wantedKey, navigate]);

  // No level known yet (a first load on this device, about a second): nothing to say yet.
  if (gate === 'unknown') return null;
  if (!available) return <Banner tone="info">{t('unavailable')}</Banner>;

  return (
    <>
      <form
        role="search"
        aria-label={t('title')}
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          search.submit();
        }}
      >
        <SearchField value={text} onChange={setText} />
        <Filters
          conversation={conversation}
          onConversation={setConversation}
          from={from}
          onFrom={setFrom}
          after={after}
          onAfter={setAfter}
          until={until}
          onUntil={setUntil}
          hasFile={hasFile}
          onHasFile={setHasFile}
        />
      </form>
      {search.unresolved.length === 0 ? null : (
        <Banner tone="warning" title={t('unresolvedTitle')}>
          <ul className="list-disc ps-5">
            {search.unresolved.map((entry) => (
              <li key={`${entry.filter}:${entry.value}`}>
                {t(
                  entry.filter === 'from'
                    ? 'unresolvedFrom'
                    : entry.filter === 'in'
                      ? 'unresolvedIn'
                      : entry.filter === 'has'
                        ? 'unresolvedHas'
                        : 'unresolvedDate',
                  {
                    value: `${entry.filter}:${entry.value}`,
                  },
                )}
              </li>
            ))}
          </ul>
        </Banner>
      )}
      <Results search={search} />
    </>
  );
}

function SearchField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const t = useT(searchMessages);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    const focus = () => {
      if (takeSearchFocus()) input.current?.focus();
    };
    focus();
    return onSearchFocusRequest(focus);
  }, []);
  return (
    <div className="flex items-end gap-2">
      <TextField
        ref={input}
        type="search"
        label={t('fieldLabel')}
        hint={t('fieldHint')}
        aria-keyshortcuts={SEARCH_SHORTCUTS}
        className="min-w-0 flex-1"
        value={value}
        autoComplete="off"
        spellCheck={false}
        onChange={(event) => {
          onChange(event.currentTarget.value);
        }}
      />
      <Button type="submit" variant="primary" className="mb-6">
        <Search aria-hidden className="size-(--yk-size-icon-sm)" />
        {t('submit')}
      </Button>
    </div>
  );
}

function Filters({
  conversation,
  onConversation,
  from,
  onFrom,
  after,
  onAfter,
  until,
  onUntil,
  hasFile,
  onHasFile,
}: {
  readonly conversation: string | undefined;
  readonly onConversation: (id: string | undefined) => void;
  readonly from: readonly string[];
  readonly onFrom: (ids: readonly string[]) => void;
  readonly after: string;
  readonly onAfter: (value: string) => void;
  readonly until: string;
  readonly onUntil: (value: string) => void;
  readonly hasFile: boolean;
  readonly onHasFile: (value: boolean) => void;
}) {
  const t = useT(searchMessages);
  const locale = useLocale();
  const namer = useConversationNamer();
  const directory = useDirectoryCache();
  const conversations = useChatSelector(conversationsOf);
  const people = useDirectoryUsers(from);
  const selectId = useId();
  const afterId = useId();
  const untilId = useId();
  const peer = (view: ConversationView) =>
    view.dmPeerId === undefined ? '' : (directory.get(view.dmPeerId)?.displayName ?? '');
  const options = sortByText(
    conversations.map((view) => ({ id: view.id, name: namer(view, peer(view)) })),
    (option) => option.name,
    locale,
  );
  const count =
    (conversation === undefined ? 0 : 1) +
    from.length +
    (after === '' ? 0 : 1) +
    (until === '' ? 0 : 1) +
    (hasFile ? 1 : 0);
  return (
    <details className="rounded-md border border-line bg-surface p-3" open={count > 0}>
      <summary className="cursor-pointer text-md font-semibold">
        {t('filters')}
        {count > 0 ? ` (${t('filterCount', { count })})` : null}
      </summary>
      <div className="mt-3 flex flex-col gap-3">
        <div className="flex flex-col gap-1">
          <label htmlFor={selectId} className="text-sm font-semibold">
            {t('inLabel')}
          </label>
          <select
            id={selectId}
            value={conversation ?? ''}
            className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md text-fg"
            onChange={(event) => {
              const value = event.currentTarget.value;
              onConversation(value === '' ? undefined : value);
            }}
          >
            <option value="">{t('inAll')}</option>
            {options.map((option) => (
              <option key={option.id} value={option.id}>
                {option.name}
              </option>
            ))}
          </select>
        </div>
        <UserPicker
          label={t('fromLabel')}
          hint={t('fromHint', { max: MAX_FROM })}
          selected={people}
          onSelectedChange={(users) => {
            onFrom(users.map((user) => user.id));
          }}
        />
        <div className="flex flex-wrap gap-4">
          <DateField id={afterId} label={t('afterLabel')} value={after} onChange={onAfter} />
          <DateField id={untilId} label={t('untilLabel')} value={until} onChange={onUntil} />
        </div>
        <p className="text-sm text-fg-muted">{t('timeZoneNote', { zone: timeZoneName() })}</p>
        <label className="flex items-center gap-2 text-md">
          <input
            type="checkbox"
            checked={hasFile}
            className="size-4 accent-(--yk-color-accent)"
            onChange={(event) => {
              onHasFile(event.currentTarget.checked);
            }}
          />
          {t('hasFileLabel')}
        </label>
      </div>
    </details>
  );
}

function timeZoneName(): string {
  return Intl.DateTimeFormat().resolvedOptions().timeZone;
}

function DateField({
  id,
  label,
  value,
  onChange,
}: {
  readonly id: string;
  readonly label: string;
  readonly value: string;
  readonly onChange: (value: string) => void;
}) {
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm font-semibold">
        {label}
      </label>
      <input
        id={id}
        type="date"
        value={value}
        className="h-(--yk-size-control-md) rounded-md border border-line-strong bg-surface px-2 text-md text-fg"
        onChange={(event) => {
          onChange(event.currentTarget.value);
        }}
      />
    </div>
  );
}

/** Directory entries for ids (names as they arrive; a placeholder until then). */
function useDirectoryUsers(ids: readonly string[]): readonly DirectoryUser[] {
  const t = useT(searchMessages);
  const directory = useDirectoryCache();
  const key = ids.join(',');
  useEffect(() => {
    if (key !== '') directory.request(key.split(','));
  }, [directory, key]);
  // The names as one value, so a name that arrives re-renders.
  const names = useSyncExternalStore(
    (listener) => directory.onChange(listener),
    () => ids.map((id) => directory.get(id)?.displayName ?? '').join('\n'),
  ).split('\n');
  return ids.map((id, index) => {
    const user = directory.get(id);
    const name = names.at(index) ?? '';
    return user ?? { id, displayName: name === '' ? t('personPending') : name, active: true };
  });
}

function Results({ search }: { readonly search: MessageSearch }) {
  const t = useT(searchMessages);
  const { status } = search;
  const summary = statusText(t, status);
  return (
    <section aria-label={t('resultsLabel')} className="flex flex-col gap-3">
      <p role="status" className="text-sm text-fg-muted">
        {status.kind === 'loading' ? <Spinner size="sm" label={t('searching')} /> : summary}
      </p>
      <StatusScreen status={status} onRetry={search.retry} />
      {status.kind === 'results' && status.results.length > 0 ? (
        <>
          <ol className="flex flex-col gap-2">
            {status.results.map((result) => (
              <ResultRow key={result.messageId} result={result} />
            ))}
          </ol>
          <MoreResults status={status} onMore={search.loadMore} />
        </>
      ) : null}
    </section>
  );
}

function statusText(t: SearchTranslate, status: SearchStatus): string {
  if (status.kind !== 'results') return '';
  return status.hasMore
    ? t('resultCountMore', { count: status.results.length })
    : t('resultCount', { count: status.results.length });
}

/** The states that are not results: each its own calm text, none an error code. */
function StatusScreen({ status, onRetry }: { status: SearchStatus; onRetry: () => void }) {
  const t = useT(searchMessages);
  const retry = (
    <Button size="sm" onClick={onRetry}>
      {t('retry')}
    </Button>
  );
  switch (status.kind) {
    case 'idle':
      return <Help />;
    case 'loading':
      return null;
    case 'refused':
      return (
        <Banner tone="warning">
          {status.reason === 'tooLong'
            ? t('refusedTooLong', { max: MAX_QUERY_UNITS })
            : status.reason === 'tooManyTerms'
              ? t('refusedTooManyTerms', { max: MAX_TERMS })
              : status.reason === 'tooManyPeople'
                ? t('refusedTooManyPeople', { max: MAX_FROM })
                : t('refusedBadRange')}
        </Banner>
      );
    case 'results':
      return status.results.length === 0 ? (
        <Calm title={t('noResultsTitle')}>{t('noResultsBody')}</Calm>
      ) : null;
    case 'failed':
      return <FailedScreen error={status.error} retry={retry} />;
  }
}

function FailedScreen({ error, retry }: { error: unknown; retry: ReactNode }) {
  const t = useT(searchMessages);
  if (hasStatus(error, 503))
    return (
      <Calm title={t('notReadyTitle')} action={retry}>
        {t('notReadyBody')}
      </Calm>
    );
  if (hasStatus(error, 429))
    return (
      <Banner tone="warning" action={retry}>
        {t('rateLimited')}
      </Banner>
    );
  // The local checks passed: the 422 left is the membership count without `in`.
  if (hasStatus(error, 422)) return <Banner tone="warning">{t('refusedMemberships')}</Banner>;
  if (hasStatus(error, 404)) return <Banner tone="warning">{t('refusedConversation')}</Banner>;
  if (hasStatus(error, 400)) return <Banner tone="warning">{t('refusedFormat')}</Banner>;
  return (
    <Banner tone="danger" action={retry}>
      {t('failed')}
    </Banner>
  );
}

function Calm({
  title,
  children,
  action,
}: {
  readonly title: string;
  readonly children: ReactNode;
  readonly action?: ReactNode;
}) {
  return (
    <div className="flex flex-col items-start gap-2 rounded-md border border-line bg-surface p-4">
      <h2 className="text-md font-semibold">{title}</h2>
      <p className="text-md text-fg-muted">{children}</p>
      {action}
    </div>
  );
}

function Help() {
  const t = useT(searchMessages);
  return (
    <div className="flex flex-col gap-2 text-md text-fg-muted">
      <p>{t('helpIntro')}</p>
      <ul className="list-disc ps-5">
        <li>{t('helpPhrase')}</li>
        <li>{t('helpFrom')}</li>
        <li>{t('helpIn')}</li>
        <li>{t('helpDates')}</li>
        <li>{t('helpHas')}</li>
        <li>{t('helpShortcut')}</li>
      </ul>
    </div>
  );
}

/** The next page: as the list's end scrolls into view, or by the button (keyboard). */
function MoreResults({
  status,
  onMore,
}: {
  readonly status: Extract<SearchStatus, { kind: 'results' }>;
  readonly onMore: () => void;
}) {
  const t = useT(searchMessages);
  const sentinel = useRef<HTMLDivElement>(null);
  const { hasMore, more } = status;
  useEffect(() => {
    const element = sentinel.current;
    if (element === null || !hasMore || more !== 'idle') return undefined;
    if (typeof IntersectionObserver === 'undefined') return undefined;
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) onMore();
    });
    observer.observe(element);
    return () => {
      observer.disconnect();
    };
  }, [hasMore, more, onMore]);
  if (!hasMore) return <p className="text-sm text-fg-muted">{t('endOfResults')}</p>;
  return (
    <div ref={sentinel} className="flex flex-col items-start gap-2">
      {more === 'failed' ? (
        <Banner tone="danger">
          {hasStatus(status.moreError, 400) ? t('cursorRefused') : t('moreFailed')}
        </Banner>
      ) : null}
      <Button size="sm" disabled={more === 'loading'} onClick={onMore}>
        {more === 'loading' ? t('searching') : t('loadMore')}
      </Button>
    </div>
  );
}

function ResultRow({ result }: { readonly result: SearchResult }) {
  const t = useT(searchMessages);
  const format = useFormatters();
  const view = useConversation(result.conversationId);
  const conversation = useConversationName(view);
  const sender = useUserName(result.senderId);
  const self = useSelfId();
  // A direct chat is named by the other person: the row does not say that name twice (P20 (gy) 5).
  const where =
    view?.type !== 'dm'
      ? t('inConversation', { name: conversation })
      : result.senderId === self
        ? t('inDirectWith', { name: conversation })
        : t('inDirect');
  return (
    <li>
      <Link
        to="/chat/$conversationId"
        params={{ conversationId: result.conversationId }}
        // A reply opens its thread beside the conversation, the reply marked there (P20 (gb)),
        // as an Activity item does.
        search={{
          seq: result.seq.toString(),
          ...(result.parentId === undefined ? {} : { thread: result.parentId }),
        }}
        className="flex flex-col gap-1 rounded-md border border-line bg-surface px-3 py-2 hover:bg-hover"
      >
        <span className="flex flex-wrap items-baseline gap-x-2 text-sm text-fg-muted">
          <span className="font-semibold text-fg">{sender}</span>
          <span>{where}</span>
          {result.parentId === undefined ? null : (
            <span className="flex items-center gap-1 [&_svg]:size-(--yk-size-icon-sm)">
              <CornerDownRight aria-hidden />
              {t('reply')}
            </span>
          )}
          <time dateTime={new Date(result.createdAt).toISOString()} className="ms-auto">
            {format.dateTime(result.createdAt)}
          </time>
        </span>
        {result.attachments !== undefined && result.attachments.length > 0 ? (
          // M4: a file message's line (the file line of the lists, with its names): its files,
          // the matched parts of a name marked, then its caption.
          <span className="text-md break-words whitespace-pre-wrap text-fg">
            <FileNames files={result.attachments} />
            {result.snippet === '' ? null : (
              <>
                {' · '}
                <Snippet text={result.snippet} highlights={result.highlights} />
              </>
            )}
          </span>
        ) : result.snippet === '' ? (
          // A hit without text and without files (a message of a kind this page does not draw).
          <span className="text-md text-fg-muted italic">{t('noText')}</span>
        ) : (
          <Snippet text={result.snippet} highlights={result.highlights} />
        )}
      </Link>
    </li>
  );
}

/**
 * The snippet as plain text (never HTML) without the marks of the message format, its highlights
 * marked (`mark`, in bold: not by colour alone); a complete `<@id>` token shows the person's name
 * and `<@everyone>` the shared word for everyone, both as plain text ({@link snippetPieces}).
 */
function Snippet({
  text,
  highlights,
}: {
  readonly text: string;
  readonly highlights: readonly { start: number; end: number }[];
}) {
  const words = useT(textMessages);
  const parts = snippetPieces(text, highlights).map((piece, index) => {
    const content =
      piece.mention !== undefined ? (
        <MentionName userId={piece.mention} />
      ) : piece.everyone === true ? (
        words('everyone')
      ) : (
        piece.text
      );
    return piece.highlight ? (
      <mark key={index} className="rounded-sm bg-selected font-semibold text-fg">
        {content}
      </mark>
    ) : (
      <Fragment key={index}>{content}</Fragment>
    );
  });
  return <span className="text-md break-words whitespace-pre-wrap text-fg">{parts}</span>;
}

/**
 * A hit's files as the file line says them (`fileLine` of `text/plainText.ts`): "File: name" for
 * one, "N files: name, name" for more; each name with its direction marks made visible (one unit
 * for one, so the server's ranges stay on their characters) and its matched parts marked. The
 * names go through the file interface's own `shownName` (a lazy module; the first load's copy in
 * `text/plainText.ts` would have to be exported to this chunk, and the first load has no room).
 */
function FileNames({ files }: { readonly files: NonNullable<SearchResult['attachments']> }) {
  const words = useT(textMessages);
  const [first] = files;
  if (files.length === 1 && first !== undefined) {
    // The name goes where the sentence puts it.
    const [before = '', after = ''] = words('fileOne', { name: NAME_SLOT }).split(NAME_SLOT);
    return (
      <>
        {before}
        <MarkedName name={first.name} highlights={first.highlights} />
        {after}
      </>
    );
  }
  return (
    <>
      {words('fileMany', { count: files.length })}
      {': '}
      {files.map((file, index) => (
        <Fragment key={index}>
          {index > 0 ? ', ' : null}
          <MarkedName name={file.name} highlights={file.highlights} />
        </Fragment>
      ))}
    </>
  );
}

/** Where a sentence puts a name (a noncharacter: never in a translation). */
const NAME_SLOT = '\uFDD0';

function MarkedName({
  name,
  highlights,
}: {
  readonly name: string;
  readonly highlights: readonly SearchHighlight[];
}) {
  const shown = shownName(name);
  const parts: ReactNode[] = [];
  let at = 0;
  for (const { start, end } of highlights) {
    if (start < at || end > shown.length || end <= start) continue;
    if (start > at) parts.push(shown.slice(at, start));
    parts.push(
      <mark key={start} className="rounded-sm bg-selected font-semibold text-fg">
        {shown.slice(start, end)}
      </mark>,
    );
    at = end;
  }
  if (at < shown.length) parts.push(shown.slice(at));
  return <span className="font-semibold">{parts}</span>;
}

function MentionName({ userId }: { readonly userId: string }) {
  const name = useUserName(userId);
  return <>@{name}</>;
}
