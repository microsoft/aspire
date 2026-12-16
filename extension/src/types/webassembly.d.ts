// web-tree-sitter >= 0.27 references `WebAssembly.Module` in its typings (Language.loadSync).
// The extension compiles with lib ES2022 only (no DOM) against @types/node 20, neither of which
// declares the WebAssembly namespace, so declare the minimal shape needed for type checking.
declare namespace WebAssembly {
    interface Module {}
}
