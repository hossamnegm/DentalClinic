import { PageSeo } from '../../core/seo/page-metadata';

/** Search descriptions of the public pages, composed only from approved facts and plain statements about each page. */
export const PUBLIC_SEO = {
  home: {
    description: (brand) =>
      `${brand.name}: ${brand.doctor.name}، ${brand.doctor.qualification}. العنوان ومواعيد العمل وأرقام الحجز والتواصل.`,
  },
  doctor: {
    description: (brand) => `${brand.doctor.name}، ${brand.doctor.qualification}، في ${brand.name}.`,
  },
  services: {
    description: (brand) => `الخدمات المتاحة للحجز في ${brand.name} ومدة موعد كل خدمة.`,
  },
  contact: {
    description: (brand) => `عنوان ${brand.name} ورابط الخريطة وأرقام الحجز والطوارئ ومواعيد العمل المعتادة.`,
  },
  privacy: {
    description: (brand) =>
      `مسودة غير معتمدة توضّح البيانات التي يتعامل معها موقع ${brand.name} عند الحجز وإدارة الحجز.`,
  },
  book: {
    description: (brand) =>
      `اختيار الخدمة واليوم والوقت في ${brand.name}. تأكيد الحجز الإلكتروني متاح فقط عند تفعيله، ويمكن الحجز بالهاتف.`,
  },
  manageBooking: {
    description: (brand) => `عرض حجزك في ${brand.name} أو إلغاؤه بعد التحقق من رقم الهاتف، عند توفّر الخدمة.`,
    noIndex: true,
  },
  notFound: {
    noIndex: true,
  },
} satisfies Record<string, PageSeo>;
