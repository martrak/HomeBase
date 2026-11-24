import type { Place } from '../../api';
import { ADDRESS, hasLocation, type Form, type SetField } from './eventForm';

/** A saved place or a typed address, and travel minutes unless it's at home. */
export function WhereFields({ form, set, places }: { form: Form; set: SetField; places: Place[] }) {
  const auto = hasLocation(form) ? 'auto' : 'none';
  return (
    <>
      <div className="row wrap">
        <label className="grow">Where
          <select value={form.location} onChange={(e) => set('location', e.target.value)}>
            <option value="">No location</option>
            {places.map((p) => <option key={p.id} value={p.id}>{p.name}{p.isHome ? ' (home)' : ''}{p.travelFromHome ? ` · ${p.travelFromHome} min` : ''}</option>)}
            <option value={ADDRESS}>Other address…</option>
          </select>
        </label>
        {form.location === ADDRESS && <label className="grow">Address<input value={form.address} onChange={(e) => set('address', e.target.value)} /></label>}
      </div>
      {/* Without a place there's nothing to estimate from, but travel typed here still counts. */}
      {form.location !== 'home' && (
        <div className="row wrap">
          <label>Travel there (min)<input type="number" min={0} placeholder={auto} value={form.travelIn} onChange={(e) => set('travelIn', e.target.value)} /></label>
          <label>Travel back (min)<input type="number" min={0} placeholder={auto} value={form.travelOut} onChange={(e) => set('travelOut', e.target.value)} /></label>
        </div>
      )}
    </>
  );
}
