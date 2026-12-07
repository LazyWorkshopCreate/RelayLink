const numericIdentifier = /^(?:0|[1-9][0-9]*)$/;
const numeric = "(?:0|[1-9][0-9]*)";
const preId = `(?:${numeric}|[0-9]*[A-Za-z-][0-9A-Za-z-]*)`;
const releasePattern = new RegExp(`^v(${numeric})\\.(${numeric})\\.(${numeric})(?:-(${preId}(?:\\.${preId})*))?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?\\.md$`);
const compare = (a, b) => a < b ? -1 : a > b ? 1 : 0;
export function orderReleaseFiles(files) {
    const releaseFiles = files.map(file => ({ file, parts: releasePattern.exec(file) })).filter(release => release.parts);
    releaseFiles.sort(({ parts: left }, { parts: right }) => {
        for (const i of [1, 2, 3]) {
            const difference = compare(BigInt(right[i]), BigInt(left[i]));
            if (difference) return difference;
        }
        if (!left[4] || !right[4]) return compare(Boolean(left[4]), Boolean(right[4]));
        const a = left[4].split("."), b = right[4].split(".");
        for (let i = 0; i < Math.min(a.length, b.length); i++) {
            if (a[i] === b[i]) continue;
            const leftNumeric = numericIdentifier.test(a[i]), rightNumeric = numericIdentifier.test(b[i]);
            if (leftNumeric !== rightNumeric) return leftNumeric ? 1 : -1;
            return leftNumeric ? compare(BigInt(b[i]), BigInt(a[i])) : compare(b[i], a[i]);
        }
        return compare(b.length, a.length);
    });
    return releaseFiles.map(release => release.file);
}
