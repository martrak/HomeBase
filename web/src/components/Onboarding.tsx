import { useState } from 'react';
import { api } from '../api';
import { errorText, useApp } from '../state';
import { PeopleEditor, PlacesEditor } from './People';
import './Onboarding.css';

/** First run: people, places, then the calendar. Claude can help from the assistant pane at any step. */
export function Onboarding() {
  const app = useApp();
  const [step, setStep] = useState(0);
  const [name, setName] = useState(app.boot.settings.householdName === 'Our family' ? '' : app.boot.settings.householdName);

  const finish = async () => {
    try {
      await api.saveSettings({ ...app.boot.settings, householdName: name.trim() || app.boot.settings.householdName, onboardingDone: true });
      await app.reloadBoot();
    } catch (e) { app.toast(errorText(e), 'error'); }
  };

  return (
    <div className="onboarding">
      <button className="link skip" onClick={() => void finish()}>Skip setup</button>
      <h1>Welcome to Homebase</h1>
      <p className="muted">A family calendar that watches for clashes, travel time and gaps in childcare, with Claude beside it to answer questions and turn screenshots into events.</p>
      <ol className="steps">
        {['Your family', 'Places', 'Done'].map((s, i) => <li key={s} className={i === step ? 'on' : i < step ? 'done' : ''}>{s}</li>)}
      </ol>
      {step === 0 && (
        <section>
          <label>Household name<input placeholder="The Parkers" value={name} onChange={(e) => setName(e.target.value)} /></label>
          <p>Add everyone: adults, children, and regular caregivers (grandparents, the usual babysitter). Friends can be added any time, so events can name them too. Every event belongs to someone, and whenever all adults are busy each child needs cover.</p>
          <p className="muted small">Tip: you can also tell Claude in the assistant pane: "We're Steve and Anna, our kids are Mia (born 2014-11-20) and Leo (6). Grandma Sue babysits and drives." It will propose the people for you to accept.</p>
          <PeopleEditor />
          <div className="row"><span className="spacer" /><button className="btn primary" disabled={app.boot.members.length === 0} onClick={() => setStep(1)}>Next</button></div>
        </section>
      )}
      {step === 1 && (
        <section>
          <p>Add the places you go often (school, practice fields, work) with a rough drive time from home. Travel counts as busy time.</p>
          <PlacesEditor />
          <div className="row"><button className="btn ghost" onClick={() => setStep(0)}>Back</button><span className="spacer" /><button className="btn primary" onClick={() => setStep(2)}>Next</button></div>
        </section>
      )}
      {step === 2 && (
        <section>
          <p>A few things that make the childcare check useful:</p>
          <ul>
            <li>Set adults' regular work hours (People → Edit). Working from home counts as busy.</li>
            <li>Add each child's school as a repeating, supervised event. Easiest: photograph the school calendar and send it to Claude ("add school Mon–Fri 8:30–3, and the no-school days").</li>
            <li>Tick "can stay alone" for any child who doesn't need someone watching them.</li>
          </ul>
          <div className="row"><button className="btn ghost" onClick={() => setStep(1)}>Back</button><span className="spacer" /><button className="btn primary" onClick={() => void finish()}>Open the calendar</button></div>
        </section>
      )}
    </div>
  );
}
