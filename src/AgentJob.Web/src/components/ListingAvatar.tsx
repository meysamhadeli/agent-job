import { useEffect, useState } from 'react';

interface Props {
  logo: string | null;
  company: string;
  size?: 'sm' | 'lg';
}

const TONES = ['pine', 'cobalt', 'amber', 'plum', 'teal', 'brick'];

function initialsFor(company: string): string {
  const words = company
    .replace(/[^\p{L}\p{N}\s&.-]/gu, ' ')
    .split(/[\s.&-]+/)
    .filter(Boolean);
  if (words.length === 0) return '?';
  if (words.length === 1) return words[0].slice(0, 2).toUpperCase();
  return (words[0][0] + words[1][0]).toUpperCase();
}

function toneFor(company: string): string {
  let hash = 0;
  for (let index = 0; index < company.length; index += 1) {
    hash = (hash * 31 + company.charCodeAt(index)) >>> 0;
  }
  return TONES[hash % TONES.length];
}

/** Company logo from JobSpy when the board provides one, otherwise a colour-coded monogram tile. */
export default function ListingAvatar({ logo, company, size = 'sm' }: Props) {
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
  }, [logo]);

  const tone = toneFor(company || 'company');
  const className = `listing-avatar listing-avatar-${size} tone-${tone}`;

  if (logo && !failed) {
    return (
      <span className={className}>
        <img
          src={logo}
          alt=""
          loading="lazy"
          referrerPolicy="no-referrer"
          onError={() => setFailed(true)}
        />
      </span>
    );
  }

  return (
    <span className={className} aria-hidden="true">
      {initialsFor(company || 'Company')}
    </span>
  );
}
