// Switches a conversation pane between the Conversation view (the readable
// transcript) and the Trajectory view (the step ledger with timing). The
// choice is remembered per browser, so every pane opens in the last view.
import { useCallback, useState } from 'react';

export type ConversationViewMode = 'conversation' | 'trajectory';

const STORAGE_KEY = 'forge.conversationViewMode';

function readMode(): ConversationViewMode {
  try {
    return localStorage.getItem(STORAGE_KEY) === 'trajectory' ? 'trajectory' : 'conversation';
  } catch {
    return 'conversation';
  }
}

export function useConversationViewMode(): [ConversationViewMode, (mode: ConversationViewMode) => void] {
  const [mode, setMode] = useState<ConversationViewMode>(readMode);
  const update = useCallback((next: ConversationViewMode) => {
    setMode(next);
    try { localStorage.setItem(STORAGE_KEY, next); } catch { /* storage unavailable: keep it for this pane only */ }
  }, []);
  return [mode, update];
}

export function ViewModeToggle(props: { mode: ConversationViewMode; onChange: (mode: ConversationViewMode) => void }): JSX.Element {
  const { mode, onChange } = props;
  return (
    <span className="view-mode-toggle" role="group" aria-label="View">
      <button type="button" aria-pressed={mode === 'conversation'} onClick={() => onChange('conversation')}
        title="The agents' conversation, newest first">Conversation</button>
      <button type="button" aria-pressed={mode === 'trajectory'} onClick={() => onChange('trajectory')}
        title="Every step the agents took, with timing: answers, tool calls, gates and verdicts">Trajectory</button>
    </span>
  );
}