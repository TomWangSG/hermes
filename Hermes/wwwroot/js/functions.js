function blazorGetTimezoneOffset() {
    return new Date().getTimezoneOffset();
}

function printPage() {
    window.print();
}

async function downloadFileFromStream(fileName, contentStreamReference) {
    const arrayBuffer = await contentStreamReference.arrayBuffer();
    const blob = new Blob([arrayBuffer]);
    const url = URL.createObjectURL(blob);

    triggerFileDownload(fileName, url);

    URL.revokeObjectURL(url);
}

// The User Guide's search reads each section's text from the page, in the order asked.
function guideSectionText(ids) {
    return ids.map(id => document.getElementById(id)?.textContent ?? '');
}

function triggerFileDownload(fileName, url) {
    const anchorElement = document.createElement('a');
    anchorElement.href = url;
    anchorElement.download = fileName ?? '';
    anchorElement.click();
    anchorElement.remove();
}