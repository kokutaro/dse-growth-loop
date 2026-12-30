import type { AppConfig } from './auth';

export function DemoPersonOptions({ config }: { config: AppConfig }) {
  return <>
    <option value="demo-person-01">相談者（架空）</option>
    {!config.demoEngineersOnly && <>
      <option value="demo-person-02">協力者（架空）</option>
      <option value="demo-person-03">別の協力者（架空）</option>
    </>}
    {config.demoEngineers?.map(({ personId, label }) =>
      <option key={personId} value={personId}>{label}（架空）</option>)}
  </>;
}
