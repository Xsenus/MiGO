// WebKit can keep the old scroll position when a distant tariff panel opens.
export function focusRate(node:HTMLElement|null) {
  if (!node) return;
  node.focus({preventScroll:true});
  const {top,bottom,height}=node.getBoundingClientRect();
  if (top<12 || bottom>window.innerHeight-12)
    node.scrollIntoView({block:height+24>window.innerHeight ? "start" : "center",behavior:"instant"});
}
