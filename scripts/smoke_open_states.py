"""Offline Chromium checks for open picker and feedback surfaces."""
from pathlib import Path
from playwright.sync_api import sync_playwright
import argparse
root=Path(__file__).resolve().parents[1]/'docs/component-lab/index.html'
parser=argparse.ArgumentParser(description="Chromium smoke for open MiGO layers")
parser.add_argument("--screenshots",type=Path)
out=parser.parse_args().screenshots
if out:
    out.mkdir(exist_ok=True,parents=True)
with sync_playwright() as p:
    b=p.chromium.launch()
    c=b.new_context(reduced_motion='reduce')
    page=c.new_page()
    for theme in ('court','night','soft'):
        for w,h in ((320,680),(390,844),(820,900),(1440,900)):
            def go(sample):
                page.set_viewport_size({'width':w,'height':h})
                page.goto(root.as_uri()+f'?theme={theme}&width={w}&proof={sample}#sample-'+sample)
                page.locator('#theme').evaluate('(e,v)=>{e.value=v;e.dispatchEvent(new Event("change",{bubbles:true}));}',theme)
                page.evaluate('document.fonts.ready')
            def visible_inside(selector):
                l=page.locator(selector)
                assert l.is_visible(),(theme,w,selector)
                assert l.evaluate("(e)=>{const r=e.getBoundingClientRect();return r.left>=-1&&r.top>=-1&&r.right<=innerWidth+1&&r.bottom<=innerHeight+1}"),(theme,w,selector,l.bounding_box())
            go('date')
            date=page.locator('#sample-date .mp-trigger[aria-haspopup=dialog]')
            date.click()
            visible_inside('.mp-calendar[open]')
            if out and w==390:page.screenshot(path=str(out/f'calendar-{theme}.png'))
            trigger=page.locator('.mp-calendar[open]')
            trigger.locator('[data-shift="1"]').click()
            assert trigger.locator('[data-date="2026-11-14"]').count()==1
            page.keyboard.press('Escape')
            assert date.evaluate('(e)=>e===document.activeElement')
            go('select')
            page.locator('#sample-select .mp-trigger').click()
            visible_inside('.mp-popup:visible')
            assert page.get_by_role('option').count()==2
            if out and w==390:page.screenshot(path=str(out/f'select-{theme}.png'))
            go('combobox')
            combo=page.locator('#sample-combobox input')
            combo.fill('Тренер')
            visible_inside('.mp-popup:visible')
            if out and w==390:page.screenshot(path=str(out/f'combobox-{theme}.png'))
            go('dialog')
            page.get_by_role('button',name='Проверить отмену').click()
            visible_inside('#demo-dialog[open]')
            if out and w in (390,1440):page.screenshot(path=str(out/f'confirm-{theme}-{w}.png'))
            page.keyboard.press('Escape')
            go('toast')
            page.locator('[data-demo-toast="error"]').click()
            visible_inside('button[aria-label="Закрыть уведомление"]')
            if out and w in (390,1440):page.screenshot(path=str(out/f'toast-{theme}-{w}.png'))
    print('60 open-state comparisons: 3 themes x 4 widths x 5 layers')
