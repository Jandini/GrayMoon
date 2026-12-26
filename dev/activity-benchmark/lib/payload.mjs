/** The fixture has the first form of the payload; the App reads all repositories from common path pages and has the number of events beside each step. */
export function payload({ manifest, pathTables, chunks, steps }) {
    const common = { schemaVersion: 1, projectionGeneration: manifest.projectionGeneration }, authors = manifest.authors;
    const pages = pathTables.flatMap((own, repoIndex) => own.map(({ firstRow, parentIndex, name }) => ({ repoIndex, firstRow, parentIndex, name }))).map((section, page) => ({ ...common, page, sections: [section] }));
    let firstStep = 0, firstEvent = 0;
    const converted = chunks.map((chunk, i) => {
        const count = chunk.steps.sha.length, own = steps.slice(firstStep, firstStep + count);
        const result = { ...common, chunk: i, firstStep, firstEvent, firstAuthor: i ? authors.length : 0, authors: i ? [] : authors, events: chunk.events,
            steps: { ...chunk.steps, committedAt: chunk.steps.time, eventCount: own.map(s => s.events.length), sideCount: own.map(() => 0) } };
        firstStep += count; firstEvent += chunk.events.kind.length;
        return result;
    });
    const repositories = manifest.repositories.map((r, i) => ({ ...r, pathCount: pathTables[i].reduce((sum, page) => sum + page.name.length, 0) }));
    return { manifest: { ...manifest, repositories, eventCount: firstEvent, pathPageCount: pages.length }, pages, chunks: converted };
}
