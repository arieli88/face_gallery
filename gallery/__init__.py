"""Face gallery: scans folders for photos and videos, groups faces by person, exports picks to ZIP. Runs offline."""
import os

MODELS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'models')
DATA = os.environ.get('FACEGALLERY_DATA') or os.path.join(os.environ.get('LOCALAPPDATA', os.path.expanduser('~')), 'FaceGallery')


class Cancelled(Exception):
    """The person stopped the work; whatever was finished is kept."""
