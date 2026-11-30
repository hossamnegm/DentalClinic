/** Files that specs read as text through `import … with { loader: 'text' }`. */
declare module '*.md' {
  const content: string;
  export default content;
}

declare module '*.html' {
  const content: string;
  export default content;
}
