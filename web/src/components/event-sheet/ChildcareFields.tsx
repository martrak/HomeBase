import type { Member, TransportMode } from '../../api';
import type { Form, SetField } from './eventForm';

/** Care / supervised / kids-along flags, and how the kids get there when they need a ride. */
export function ChildcareFields({ form, set, rides, drivers }: { form: Form; set: SetField; rides: boolean; drivers: Member[] }) {
  const unset = form.supervised ? 'Not set' : 'Anyone free';
  return (
    <fieldset className="cover">
      <legend>Childcare</legend>
      <label className="check"><input type="checkbox" checked={form.kind === 'care'} onChange={(e) => set('kind', e.target.checked ? 'care' : 'normal')} /> Care event (someone looks after the children listed)</label>
      <label className="check"><input type="checkbox" checked={form.supervised} onChange={(e) => set('supervised', e.target.checked)} /> Supervised (school, camp, coached practice)</label>
      <label className="check"><input type="checkbox" checked={form.kidsAlong} onChange={(e) => set('kidsAlong', e.target.checked)} /> Kids come along with the adults</label>
      {rides && (
        <div className="row wrap">
          <label>Getting there
            <select value={form.transport} onChange={(e) => set('transport', e.target.value as TransportMode | '')}>
              <option value="">Needs a ride (default)</option>
              <option value="needs_ride">Needs a ride</option>
              <option value="self">Goes by themselves</option>
              <option value="arranged">Arranged (carpool…)</option>
            </select>
          </label>
          {form.transport === 'arranged'
            ? <label className="grow">Who<input value={form.transportNote} onChange={(e) => set('transportNote', e.target.value)} placeholder="Carpool with the Smiths" /></label>
            : <>
              <DriverSelect label="Drop-off" value={form.driverOut} onChange={(v) => set('driverOut', v)} drivers={drivers} unset={unset} />
              <DriverSelect label="Pick-up" value={form.driverBack} onChange={(v) => set('driverBack', v)} drivers={drivers} unset={unset} />
            </>}
        </div>
      )}
    </fieldset>
  );
}

function DriverSelect({ label, value, onChange, drivers, unset }: { label: string; value: string; onChange: (id: string) => void; drivers: Member[]; unset: string }) {
  return (
    <label>{label}
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">{unset}</option>
        {drivers.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
      </select>
    </label>
  );
}
