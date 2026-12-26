import { framesOfPage } from './summary.mjs';

/** The browser's own record of the frames of the page it handed to the screen (DrawFrame), in ms, only between the two marks that the page sets around the measured part. */
export async function trace(browser) {
    const events = [];
    const off = browser.on('Tracing.dataCollected', data => events.push(...data.value.filter(e => ['DrawFrame', 'segment-start', 'segment-end'].includes(e.name))));
    await browser.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['disabled-by-default-devtools.timeline.frame', 'devtools.timeline.frame', 'blink.user_timing'], excludedCategories: ['*'] } });
    return async () => {
        const done = new Promise(r => { const stop = browser.on('Tracing.tracingComplete', end => { stop(); r(end); }); });
        await browser.send('Tracing.end');
        const { dataLossOccurred } = await done; off();
        if (dataLossOccurred) throw new Error('The browser lost a part of its record of the shown frames.');
        return framesOfPage(events);
    };
}
