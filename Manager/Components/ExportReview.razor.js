export async function download(name, stream) {
    const url = URL.createObjectURL(new Blob([await stream.arrayBuffer()], {type: "application/yaml"}));
    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = name;
    anchor.click();
    setTimeout(() => URL.revokeObjectURL(url), 30000);
}
