import { useEffect, useEffectEvent } from "react";

// Only a signal to discard a cached view. Authority is always checked by the API.
const name = "migo-club-access";
let sender: string | undefined;

type Change = "access" | "directory" | "restore";

export function accessChanged(kind: Change = "access") {
  if (typeof BroadcastChannel === "undefined") return;
  const channel = new BroadcastChannel(name);
  sender ??= crypto.randomUUID();
  channel.postMessage({ sender, kind });
  channel.close();
}

export function useAccessChange(clear: (kind: Change) => void) {
  const onChange = useEffectEvent(clear);
  useEffect(() => {
    const channel = typeof BroadcastChannel !== "undefined" ? new BroadcastChannel(name) : null;
    if (channel) channel.onmessage = event => {
      if (event.data?.sender !== sender) onChange(event.data?.kind ?? "access");
    };
    const restore = (e: PageTransitionEvent) => { if (e.persisted) onChange("restore"); };
    window.addEventListener("pageshow", restore);
    return () => { channel?.close(); window.removeEventListener("pageshow", restore); };
  }, []);
}
