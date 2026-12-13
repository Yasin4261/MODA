import { useEffect, useState, type KeyboardEvent } from 'react'
import type { ProductImage } from './catalog'
import { useText } from './language'

function imageKey(image: ProductImage, index: number) {
  return `${image.id}:${image.url}:${index}`
}

export function ProductGallery({ images, name }: { images: ProductImage[]; name: string }) {
  const t = useText()
  const [activeIndex, setActiveIndex] = useState(0)
  const [failedImages, setFailedImages] = useState<Set<string>>(() => new Set())
  const imageSignature = images.map(imageKey).join('\u0000')

  useEffect(() => {
    setActiveIndex(0)
    setFailedImages(new Set())
  }, [imageSignature])

  if (images.length === 0) {
    return <div className="detail-photo-gallery" role="region" aria-label={t('Photo gallery')}>
      <div className="photo-empty" role="img" aria-label={t('Photo unavailable')}>{t('Photo unavailable')}</div>
    </div>
  }

  const selectedIndex = Math.min(activeIndex, images.length - 1)
  const selectedImage = images[selectedIndex]
  const selectedKey = imageKey(selectedImage, selectedIndex)
  const selectedFailed = failedImages.has(selectedKey)
  const markFailed = (key: string) => setFailedImages(current => new Set(current).add(key))
  const move = (offset: number) => setActiveIndex(index => (index + offset + images.length) % images.length)
  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (images.length < 2) return
    if (event.key === 'ArrowLeft') {
      event.preventDefault()
      move(-1)
    } else if (event.key === 'ArrowRight') {
      event.preventDefault()
      move(1)
    }
  }

  return <div className="detail-photo-gallery" role="region" aria-label={t('Photo gallery')}
    tabIndex={images.length > 1 ? 0 : undefined} onKeyDown={handleKeyDown}>
    <div className="gallery-stage">
      {selectedFailed
        ? <div className="photo-empty" role="img" aria-label={t('Photo unavailable')}>{t('Photo unavailable')}</div>
        : <img className="product-photo" src={selectedImage.url} alt={selectedImage.altText || name}
          onError={() => markFailed(selectedKey)} />}
    </div>
    {images.length > 1 && <>
      <div className="gallery-controls" role="group" aria-label={t('Photo navigation')}>
        <button type="button" aria-label={t('Previous photo')} onClick={() => move(-1)}>
          <span aria-hidden="true">←</span>
        </button>
        <span className="gallery-count" aria-live="polite">{selectedIndex + 1} {t('of')} {images.length}</span>
        <button type="button" aria-label={t('Next photo')} onClick={() => move(1)}>
          <span aria-hidden="true">→</span>
        </button>
      </div>
      <div className="gallery-thumbnails" role="group" aria-label={t('Choose a photo')}>
        {images.map((image, index) => {
          const key = imageKey(image, index)
          const failed = failedImages.has(key)
          return <button type="button" className="gallery-thumbnail" key={key}
            aria-label={`${t('Show photo')} ${index + 1} ${t('of')} ${images.length}${failed ? `, ${t('Photo unavailable')}` : ''}`}
            aria-pressed={selectedIndex === index} onClick={() => setActiveIndex(index)}>
            {failed
              ? <span className="gallery-thumbnail-empty" aria-hidden="true" />
              : <img className="product-photo" src={image.url} alt="" loading="lazy" onError={() => markFailed(key)} />}
          </button>
        })}
      </div>
    </>}
  </div>
}
