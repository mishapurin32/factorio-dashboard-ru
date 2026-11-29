import { itemLabel, statusLabel } from "../lib/i18n";
import { Panel } from "./Panel";
import { ItemIcon } from "./ItemIcon";
import { ROOT_COLOR } from "./ShortageTree";
import { fmtAmount, useRootCauses, type RootCause } from "../lib/shortages";

// Warum die Wurzel fehlt: der dominante Status ihrer eigenen Maschinen. Steht das
// Item in keiner Gruppe, wird es hier gar nicht gefertigt (Erz, Import, Handcraft).
function reason(rc: RootCause): { text: string; color: string } {
  if(!rc.produced) return { text: "не производится на планете", color: "#9ca3af" };
  const top = (Object.entries(rc.ownStatus) as [string, number][])
    .filter(([name, cnt]) => cnt > 0 && name !== "working")
    .sort(([, a], [, b]) => b - a)[0];
  if(!top) return { text: "все работают — не хватает выработки", color: "#eab308" };
  return { text: `${statusLabel(top[0])} · ${top[1]}`, color: "#ef4444" };
}

// Die Wurzel-Ursachen: Items, die fehlen, ohne dass ihnen selbst etwas fehlt.
// Genau die muss man reparieren — alles darueber loest sich von allein.
export function ShortagesPanel({ assemblers }: { assemblers: any }) {
  const roots = useRootCauses(assemblers);
  const shown = roots.slice(0, 10);
  return (
    <Panel title="Узкие места (первопричины)" right={
      <span className="text-xs text-gray-500">
        {roots.length === 0 ? "—" : `${roots.length} ${roots.length === 1 ? "причина" : "причин"}`}
      </span>
    }>
      {shown.map(rc => {
        const r = reason(rc);
        return (
          <div key={rc.item}
            className="grid grid-cols-[minmax(9rem,1fr)_auto_auto_minmax(6rem,14rem)] gap-3
              items-center text-sm rounded px-1 -mx-1 py-0.5 hover:bg-white/10 transition-colors">
            <span className=" whitespace-nowrap">
              <ItemIcon name={rc.item} size={18} fallback={null} />
              <span style={{ color: ROOT_COLOR }}>{itemLabel(rc.item)}</span>
            </span>
            <span className="text-gray-400 tabular-nums w-16 text-right"
              title="суммарный дефицит по всем ожидающим автоматам">
              {fmtAmount(rc.amount)}
            </span>
            <span className="text-xs text-gray-400 w-32 whitespace-nowrap" title={r.text} style={{ color: r.color }}>
              {r.text}
            </span>
            <span className="flex items-center gap-1 text-xs text-gray-500 justify-end"
              title={`блокирует: ${rc.blockedItems.map(itemLabel).join(", ")}`}>
              {rc.machines > 0 && <span className="tabular-nums mr-1">{rc.machines} авт.</span>}
              {rc.blockedItems.slice(0, 5).map(b => <ItemIcon key={b} name={b} size={14} />)}
              {rc.blockedItems.length > 5 && <span>+{rc.blockedItems.length - 5}</span>}
            </span>
          </div>
        );
      })}
      {roots.length > shown.length && (
        <span className="text-xs text-gray-600">… +{roots.length - shown.length} ещё</span>
      )}
      {roots.length === 0 && (
        <span className="text-ok text-sm">узких мест нет — всем автоматам хватает сырья</span>
      )}
    </Panel>
  );
}
