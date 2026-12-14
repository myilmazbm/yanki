import { useRouter } from '@tanstack/react-router';
import { memo } from 'react';
import type { MouseEvent, ReactNode } from 'react';
import { useSelfId, useUserName } from '../../data/index.ts';
import { leaveMeetingLink } from '../../platform/meetingLink.ts';
import { cx, useT } from '../../ui/index.ts';
import { appAddress } from '../../text/appLink.ts';
import type { AppAddress } from '../../text/appLink.ts';
import { parseBody } from '../../text/format.ts';
import { textMessages } from '../../text/messages.ts';
import type { Block, Inline, MentionList } from '../../text/format.ts';
import { timelineMessages } from './messages.ts';
import { parseSeq, requestJumpAgain } from './target.ts';

/**
 * A message body drawn from the K12 format. The body is parsed into nodes and every node becomes
 * a React element whose text is a child, so nothing of a body ever reaches the DOM as HTML (T13).
 * Links carry only the schemes the parser allowed and open in a new tab without an opener or a
 * referrer; a link to one of the app's own addresses is followed in this tab ({@link AppLink}).
 */
export const Body = memo(function Body({
  body,
  mentions,
}: {
  body: string;
  mentions?: MentionList | undefined;
}) {
  const blocks = parseBody(body, mentions);
  return <div className="min-w-0 break-words">{renderBlocks(blocks, 'b')}</div>;
});

function renderBlocks(blocks: readonly Block[], prefix: string): ReactNode[] {
  return blocks.map((block, index) => {
    const key = `${prefix}${String(index)}`;
    switch (block.t) {
      case 'p':
        // `pre-wrap`: indentation and runs of spaces are text (closed structures keep their source).
        return (
          <p key={key} className="whitespace-pre-wrap">
            {renderInlines(block.c, key, false)}
          </p>
        );
      case 'pre':
        return (
          <pre
            key={key}
            className="my-1 overflow-x-auto rounded-md border border-line bg-sunken p-2 font-mono text-sm"
            {...(block.lang === undefined ? {} : { 'data-lang': block.lang })}
          >
            <code>{block.v}</code>
          </pre>
        );
      case 'quote':
        return (
          <blockquote key={key} className="my-1 border-s-2 border-line-strong ps-3 text-fg-muted">
            {renderBlocks(block.c, key)}
          </blockquote>
        );
      case 'list': {
        const items = block.items.map((item, itemIndex) => (
          <li key={`${key}i${String(itemIndex)}`}>
            {renderBlocks(item, `${key}i${String(itemIndex)}`)}
          </li>
        ));
        return block.ordered ? (
          <ol key={key} start={block.start} className="my-1 list-decimal ps-6">
            {items}
          </ol>
        ) : (
          <ul key={key} className="my-1 list-disc ps-6">
            {items}
          </ul>
        );
      }
    }
  });
}

function renderInlines(nodes: readonly Inline[], prefix: string, inLink: boolean): ReactNode[] {
  return nodes.map((node, index) => {
    const key = `${prefix}.${String(index)}`;
    switch (node.t) {
      case 'text':
        return node.v;
      case 'br':
        return <br key={key} />;
      case 'code':
        return (
          <code key={key} className="rounded-sm bg-sunken px-1 font-mono text-sm">
            {node.v}
          </code>
        );
      case 'em':
        return <em key={key}>{renderInlines(node.c, key, inLink)}</em>;
      case 'strong':
        return (
          <strong key={key} className="font-semibold">
            {renderInlines(node.c, key, inLink)}
          </strong>
        );
      case 'del':
        return <del key={key}>{renderInlines(node.c, key, inLink)}</del>;
      case 'link': {
        // A bare address inside a link's text stays text: links do not nest.
        if (inLink) return <span key={key}>{renderInlines(node.c, key, true)}</span>;
        const address = appAddress(node.href, window.location.origin);
        if (address !== undefined)
          return (
            <AppLink key={key} href={node.href} address={address}>
              {renderInlines(node.c, key, true)}
            </AppLink>
          );
        return (
          <a
            key={key}
            href={node.href}
            target="_blank"
            rel="noopener noreferrer"
            className={linkClass}
          >
            {renderInlines(node.c, key, true)}
          </a>
        );
      }
      case 'mention':
        return <Mention key={key} userId={node.userId} />;
      case 'everyone':
        return <Everyone key={key} />;
    }
  });
}

const linkClass = 'text-accent-fg underline underline-offset-2 hover:text-accent-hover';

/**
 * A link to the app's own address (P20 (gi)): drawn as any link, with its own address, and
 * followed by the router in this tab, a message link jumping to its message; a meeting's link is
 * handed to the calls chunk in this tab (P43 b). A modified click (a new tab or window asked for)
 * is left to the browser.
 */
function AppLink({
  href,
  address,
  children,
}: {
  readonly href: string;
  readonly address: AppAddress;
  readonly children: ReactNode;
}) {
  const router = useRouter();
  const follow = (event: MouseEvent<HTMLAnchorElement>): void => {
    if (event.defaultPrevented || event.button !== 0) return;
    if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    if (address.to === '/meet') {
      // Left in this tab for the calls chunk, which opens it at once; the address shown stays.
      leaveMeetingLink(address.href);
      return;
    }
    if (address.to === '/teams/$teamId') {
      void router.navigate({ to: address.to, params: { teamId: address.teamId } });
      return;
    }
    const target = {
      to: address.to,
      params: { conversationId: address.conversationId },
      search: address.search,
    };
    // The address already shown (a second click while the jump it made lasts): the router would
    // not move, so the timeline jumps again itself.
    const seq = parseSeq(address.search.seq);
    const current = router.latestLocation;
    if (
      seq !== undefined &&
      router.buildLocation(target).pathname === current.pathname &&
      parseSeq(searchField(current.search, 'seq')) === seq &&
      searchField(current.search, 'thread') === address.search.thread
    ) {
      requestJumpAgain(address.conversationId, seq);
      return;
    }
    void router.navigate(target);
  };
  return (
    <a href={href} rel="noopener noreferrer" className={linkClass} onClick={follow}>
      {children}
    </a>
  );
}

/** A search parameter of the address shown, as the router parsed it (a number for `seq=5`). */
function searchField(search: object, name: 'seq' | 'thread'): unknown {
  return (search as Partial<Record<'seq' | 'thread', unknown>>)[name];
}

const mentionClass = 'rounded-sm px-0.5 font-semibold';

/**
 * A mention reads as one to a screen reader too (P20 (gc)): a hidden word before the name, so it
 * is told apart from the same characters typed by hand, which only colour tells a sighted reader.
 */
function MentionWord() {
  const t = useT(timelineMessages);
  // Out of a selection and its copy: the word is for screen readers, never on the clipboard.
  return <span className="sr-only select-none">{`${t('mentionLabel')} `}</span>;
}

function Mention({ userId }: { userId: string }) {
  const name = useUserName(userId);
  const self = useSelfId();
  return (
    <span
      className={cx(
        mentionClass,
        userId === self ? 'bg-selected text-accent-fg' : 'text-accent-fg',
      )}
    >
      <MentionWord />@{name}
    </span>
  );
}

function Everyone() {
  const t = useT(textMessages);
  return (
    <span className={cx(mentionClass, 'bg-selected text-accent-fg')}>
      <MentionWord />
      {t('everyone')}
    </span>
  );
}
