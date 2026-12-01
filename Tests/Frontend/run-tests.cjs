"use strict";

const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { spawnSync } = require("node:child_process");
const root = path.resolve(__dirname, "../..");

process.chdir(root);

if (process.argv[2] === "--worker") {
    globalThis.load = loadSource;
    globalThis.print = console.log;
    globalThis.quit = process.exit;
    loadSource(process.argv[3]);
} else {
    const files = fs.readdirSync(__dirname).filter(file => file.endsWith("Tests.js")).sort();
    let failures = 0;

    for (const file of files) {
        const result = spawnSync(process.execPath, [__filename, "--worker", `Tests/Frontend/${file}`], {
            cwd: root,
            encoding: "utf8"
        });
        const output = `${result.stdout ?? ""}${result.stderr ?? ""}`.trim();
        const failed = result.status !== 0 || /\b\w*Error\b/.test(output);

        console.log(`${file}: ${failed ? "FAIL" : "PASS"} ${output}`);
        failures += Number(failed);
    }

    console.log(`${files.length - failures}/${files.length} frontend scripts passed.`);
    process.exitCode = failures === 0 ? 0 : 1;
}

/**
 * Loads an existing classic-script fixture into its isolated Node worker without changing its assertions.
 *
 * @param {string} filename - Repository-relative source or fixture path.
 * @returns {void} Does not return a value.
 */
function loadSource(filename) {
    vm.runInThisContext(fs.readFileSync(filename, "utf8"), { filename });
}
