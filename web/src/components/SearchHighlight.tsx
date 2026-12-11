import { Fragment } from 'react'

/** The space-separated words of a search box, without duplicates. */
function searchTerms(keyword: string): string[] {
  return [...new Set(keyword.trim().split(/\s+/).filter(Boolean))]
}

const escape = (term: string) => term.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')

/** Shows `text` with every case-insensitive occurrence of the search words marked. */
export default function SearchHighlight({ text, keyword }: { text: string | null | undefined; keyword: string }) {
  const value = text ?? ''
  const terms = searchTerms(keyword)
  if (!value || terms.length === 0) return <>{value}</>
  // Longer words first, so "ab" wins over "a" where both match.
  const pattern = new RegExp(`(${terms.sort((a, b) => b.length - a.length).map(escape).join('|')})`, 'gi')
  return <>{value.split(pattern).map((part, index) => index % 2 === 1
    // oxlint-disable-next-line react/no-array-index-key -- Pieces of one string have no identity beyond their position.
    ? <mark key={index} className="search-hit">{part}</mark> : <Fragment key={index}>{part}</Fragment>)}</>
}
