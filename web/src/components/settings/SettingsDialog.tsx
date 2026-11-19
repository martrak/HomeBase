import { PeopleEditor, PlacesEditor } from '../People';
import { Sheet } from '../Sheet';
import { AssistantSettings } from './AssistantSettings';
import { AccountSettings } from './AccountSettings';
import { HouseholdSettings } from './HouseholdSettings';
import { NotesEditor } from './NotesEditor';

const tabs: { key: string; label: string }[] = [
  { key: 'household', label: 'Household' },
  { key: 'people', label: 'People' },
  { key: 'places', label: 'Places' },
  { key: 'notes', label: 'Notes' },
  { key: 'assistant', label: 'Assistant' },
  { key: 'account', label: 'Account' },
];

export function SettingsDialog({ tab, onTab, onClose }: { tab: string; onTab: (t: string) => void; onClose: () => void }) {
  const nav = (
    <nav className="tabs">
      {tabs.map((t) => <button key={t.key} className={tab === t.key ? 'on' : ''} onClick={() => onTab(t.key)}>{t.label}</button>)}
    </nav>
  );
  return (
    <Sheet title="Settings" variant="dialog" onClose={onClose} nav={nav}>
      {tab === 'household' && <HouseholdSettings />}
      {tab === 'people' && <PeopleEditor />}
      {tab === 'places' && <PlacesEditor />}
      {tab === 'notes' && <NotesEditor />}
      {tab === 'assistant' && <AssistantSettings />}
      {tab === 'account' && <AccountSettings />}
    </Sheet>
  );
}
